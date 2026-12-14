// deploy: ggx-collect.nightwhispertl.workers.dev
// Receives untranslated story scenes from GGX launchers and stores them in the GitHub repo
// (branch "collect", folder scenes/). The GitHub token lives only here, as a Worker secret.
//
// POST /submit  {"launcher":"1.0.6","edition":"erolabs","scenes":[{...scene json from the plugin...}]}
// -> {"ok":true,"stored":N,"dup":M,"bad":K}

const REPO = "nightwhispertl/GirlsGardenXRU";
const BRANCH = "collect";
const MAX_BODY = 1_000_000;      // bytes per request
const MAX_SCENES = 20;           // free plan: 50 subrequests per invocation
const MAX_SCENE = 64_000;        // bytes per scene
const PER_IP_PER_MIN = 6;

const hits = new Map(); // best-effort per-isolate rate limit
const json = (o, status = 200) => new Response(JSON.stringify(o), { status, headers: { "content-type": "application/json" } });

async function sha1hex(s) {
  const d = await crypto.subtle.digest("SHA-1", new TextEncoder().encode(s));
  return [...new Uint8Array(d)].slice(0, 8).map(b => b.toString(16).padStart(2, "0")).join("");
}

function b64(s) {
  const bytes = new TextEncoder().encode(s);
  let bin = "";
  for (let i = 0; i < bytes.length; i += 0x8000) bin += String.fromCharCode(...bytes.subarray(i, i + 0x8000));
  return btoa(bin);
}

function clean(scene) {
  if (!scene || typeof scene !== "object" || !Array.isArray(scene.lines) || scene.lines.length === 0 || scene.lines.length > 600) return null;
  const str = (v, n) => (typeof v === "string" ? v.slice(0, n) : undefined);
  const lines = [];
  for (const l of scene.lines) {
    if (!l || typeof l.en !== "string") return null;
    const o = { en: l.en.slice(0, 2000) };
    if (l.sp) o.sp = str(l.sp, 100);
    if (l.ru) o.ru = str(l.ru, 2000);
    if (l.miss) o.miss = true;
    lines.push(o);
  }
  const out = {
    v: 1, plugin: str(scene.plugin, 20), pack: str(scene.pack, 30), time: str(scene.time, 30),
    anchors: Number(scene.anchors) | 0, gapFilled: Number(scene.gapFilled) | 0, delta: Number(scene.delta) | 0,
    lines,
  };
  if (Array.isArray(scene.names)) out.names = scene.names.filter(n => typeof n === "string").slice(0, 50).map(n => n.slice(0, 100));
  return out;
}

async function store(env, scene, meta) {
  const name = await sha1hex(scene.lines.map(l => l.en).join("\n"));
  const body = JSON.stringify({ ...scene, launcher: meta.launcher, edition: meta.edition }, null, 1);
  if (body.length > MAX_SCENE) return "bad";
  for (let attempt = 0; ; attempt++) {
  const r = await fetch(`https://api.github.com/repos/${REPO}/contents/scenes/${name}.json`, {
    method: "PUT",
    headers: {
      authorization: `Bearer ${env.GH_TOKEN}`,
      accept: "application/vnd.github+json",
      "user-agent": "ggx-collect-worker",
    },
    body: JSON.stringify({ message: `scene ${name}`, content: b64(body), branch: BRANCH }),
  });
  if (r.status === 201) return "stored";
  if (r.status === 422) return "dup"; // file already exists (no sha given)
  if (r.status === 409 && attempt < 2) { await new Promise(f => setTimeout(f, 400 * (attempt + 1))); continue; } // branch moved, retry
  throw new Error(`github ${r.status}`);
  }
}

export default {
  async fetch(req, env) {
    const url = new URL(req.url);
    if (req.method === "GET" && url.pathname === "/") return json({ ok: true, service: "ggx-collect" });
    if (req.method !== "POST" || url.pathname !== "/submit") return json({ error: "not found" }, 404);

    const ip = req.headers.get("cf-connecting-ip") || "?";
    const now = Date.now();
    const h = (hits.get(ip) || []).filter(t => now - t < 60_000);
    if (h.length >= PER_IP_PER_MIN) return json({ error: "slow down" }, 429);
    h.push(now); hits.set(ip, h);
    if (hits.size > 5000) hits.clear();

    const len = Number(req.headers.get("content-length") || 0);
    if (len > MAX_BODY) return json({ error: "too big" }, 413);
    let data;
    try { const t = await req.text(); if (t.length > MAX_BODY) return json({ error: "too big" }, 413); data = JSON.parse(t); }
    catch { return json({ error: "bad json" }, 400); }
    if (!data || !Array.isArray(data.scenes)) return json({ error: "bad request" }, 400);
    const meta = { launcher: String(data.launcher || "").slice(0, 20), edition: String(data.edition || "").slice(0, 20) };

    const res = { ok: true, stored: 0, dup: 0, bad: 0 };
    for (const raw of data.scenes.slice(0, MAX_SCENES)) {
      const sc = clean(raw);
      if (!sc) { res.bad++; continue; }
      try { res[await store(env, sc, meta)]++; }
      catch (e) { return json({ ok: false, error: String(e.message || e), ...res }, 502); }
    }
    return json(res);
  },
};
