// Direct TypeScript port of RuStore.cs:
// Loads ru_pack.json (or bundled gzipped libggxru-pack.so via fflate),
// supports exact lookup, recursive UI format templates, and whole-scene
// diagonal anchor alignment + 1-to-1 gap interpolation for Official EN -> direct JP->RU.
import { gunzipSync } from "fflate/browser";
import * as fs from "./fs.js";
import * as log from "./log.js";

interface FormatRule {
    pattern: RegExp;
    argOrder: number[];
    template: string;
    anchor: string;
    /** Short literal rules ("Top {0}", "{0} left") only fire when every capture holds a digit. */
    needDigits: boolean;
}

/** Tokenized query: sorted known token ids + weight of tokens unknown to the story dictionary. */
interface Query {
    ids: Int32Array;
    unkW: number;
    w: number;
    content: number;
}

const TOKEN_RE = /[a-z]{2,}/g;
const PUNCT_ONLY_RE = /^[\s.\u2026!?\-\u2014\u2013~\u266a\u2661,:;"'()[\]\u300c\u300d\u300e\u300f]+$/;
const NUMERIC_SHORT_RE = /^[\d\s.,+\-/:%KMBkmbxX]+$/;
const PLACEHOLDER_RE = /\{(\d+)(?::[^}]+)?\}/g;

const STOP_WORDS = new Set([
    "the", "and", "that", "this", "for", "with", "you", "your", "are", "was", "were",
    "have", "has", "had", "not", "but", "from", "they", "them", "its", "it", "to", "of",
    "in", "on", "at", "is", "be", "as", "or", "an", "my", "me", "we", "he", "she", "do",
]);

function readGzippedText(gzPath: string, cacheDir: string): string {
    // Decompress once into cacheDir/ru_pack_bundled.json and read via native C++ File.readAllText
    // (avoids JS String.fromCharCode.apply stack overflow on Android V8 and skips gunzip on future launches!)
    const st = fs.statFile(gzPath);
    const sig = `${gzPath}:${st?.size ?? 0}:${st?.mtime ?? 0}`;
    const cacheJson = `${cacheDir}/ru_pack_bundled.json`;
    const cacheMeta = `${cacheDir}/ru_pack_bundled.meta`;

    if (fs.exists(cacheJson) && fs.exists(cacheMeta)) {
        try {
            if (File.readAllText(cacheMeta).trim() === sig) {
                return File.readAllText(cacheJson);
            }
        } catch { }
    }

    const t0 = Date.now();
    const gz = fs.readAllBytes(gzPath);
    const raw = gunzipSync(gz);
    fs.writeAllBytes(cacheJson, raw);
    File.writeAllText(cacheMeta, sig);
    log.info(`RuStore: extracted bundled pack (${(raw.length / (1024 * 1024)).toFixed(2)} MB) in ${Date.now() - t0} ms`);
    return File.readAllText(cacheJson);
}

/** whitespace-insensitive key: "line\nbreak" == "line break" */
export function flat(s: string): string {
    return s ? normalize(s).replace(/\s+/g, " ") : s;
}

export function normalize(s: string): string {
    if (!s) return s;
    return s
        .replace(/\r\n/g, "\n")
        .replace(/\\r\\n/g, "\n")
        .replace(/\\n/g, "\n")
        .replace(/\u2026/g, "...")
        .replace(/\u2011/g, "-")
        .replace(/\u00a0/g, " ")
        .trim();
}

/** Loose key for short interjections: "W-what!?" == "Wh-what?!" == "What!?" */
export function shortKey(s: string): string | null {
    if (!s) return null;
    let t = s.toLowerCase()
        .replace(/<[^>]+>/g, " ")
        .replace(/[‘’ʼ`]/g, "'")
        .replace(/'(s|re|m|ll|ve|d)\b/g, " $1")
        .replace(/n't\b/g, " not");
    // stutters: "w-what", "wh-wh-what", "t-that"
    t = t.replace(/\b([a-z]{1,3})-(?=[a-z])/g, (whole, p, off, str) => {
        const rest = str.substring(off + whole.length);
        return rest.startsWith(p) ? "" : whole;
    });
    t = t.replace(/[^a-z0-9 ]+/g, " ").replace(/([a-z])\1{2,}/g, "$1$1").replace(/\s+/g, " ").trim();
    if (!t) return null;
    const words = t.split(" ").length;
    return words <= 4 ? t : null;
}

function endClass(s: string): string {
    s = s.replace(/[\s"»”']+$/, "");
    const tail = s.slice(-4), q = tail.indexOf("?") >= 0, e = tail.indexOf("!") >= 0;
    if (q && e) return "?!";
    if (q) return "?";
    if (e) return "!";
    if (/(\.\.\.|…)$/.test(s)) return "...";
    if (/[—–-]$/.test(s)) return "—";
    return ".";
}

const TAG_STRIP_RE = /<[^>]+>/g;
const MID_SENTENCE_NL_RE = /(?<=[а-яёА-ЯЁ,»)])\s*\n\s*(?=[а-яёА-ЯЁ«(])/g;
const ALNUM_CHAR_RE = /[А-Яа-яЁёA-Za-z0-9]/;

export function protectHyphensAndDashes(s: string): string {
    if (!s) return s;
    if (s.indexOf("-") < 0 && s.indexOf(" —") < 0) return s;
    if (s[0] === "{" && s.indexOf('"Performances"') >= 0) return s;

    let out: string[] | null = null;
    const n = s.length;
    let inTag = false;
    for (let i = 0; i < n; i++) {
        const c = s[i];
        if (c === "<" && !inTag && s.indexOf(">", i + 1) > i) {
            inTag = true;
            continue;
        }
        if (c === ">" && inTag) {
            inTag = false;
            continue;
        }
        if (inTag) continue;

        if (c === "-" && i > 0 && i + 1 < n && ALNUM_CHAR_RE.test(s[i - 1]) && ALNUM_CHAR_RE.test(s[i + 1])) {
            if (!out) out = s.split("");
            out[i] = "\u2011";
        } else if (c === " " && i + 1 < n && s[i + 1] === "—") {
            if (!out) out = s.split("");
            out[i] = "\u00a0";
        }
    }
    return out ? out.join("") : s;
}

function endsWithSentenceStop(vis: string): boolean {
    if (!vis) return false;
    const ch = vis[vis.length - 1];
    return ch === "." || ch === "!" || ch === "?" || ch === "…" || ch === "»" || ch === '"' || ch === ")";
}

export function formatScenarioLine(ru: string, stripAll: boolean): string {
    if (!ru) return ru;
    if (ru.indexOf("\r") >= 0) ru = ru.replace(/\r\n/g, "\n").replace(/\r/g, "\n");
    if (ru.indexOf("\n") >= 0) {
        if (stripAll) {
            ru = ru.replace(/\s*\n\s*/g, " ").trim();
        } else {
            const parts = ru.split("\n");
            let keepBreak = false;
            if (parts.length === 2) {
                const p0 = parts[0].trim();
                const p1 = parts[1].trim();
                const v0 = p0.replace(TAG_STRIP_RE, "");
                const v1 = p1.replace(TAG_STRIP_RE, "");
                if (v0.length >= 1 && v0.length <= 48 && v1.length <= 58 && endsWithSentenceStop(v0)) {
                    ru = p0 + "\n" + p1;
                    keepBreak = true;
                }
            }
            if (!keepBreak) {
                ru = parts.map(p => p.trim()).filter(p => p.length > 0).join(" ");
            }
        }
    }
    return protectHyphensAndDashes(ru);
}

export function reflowUiProseAndProtect(s: string): string {
    if (!s || s[0] === "{") return s;
    if (s.indexOf("\n") >= 0 && s.length > 34) {
        const low = s.toLowerCase();
        const structured =
            low.includes("<size=") ||
            low.includes("<align=") ||
            s.indexOf("[") >= 0 ||
            s.indexOf("•") >= 0 ||
            s.indexOf("※") >= 0 ||
            s.indexOf("◆") >= 0;

        if (!structured) {
            let colonLines = 0;
            const lines = s.split("\n");
            for (const ln of lines) if (ln.indexOf(":") >= 0) colonLines++;
            if (colonLines < 2) {
                s = s.replace(MID_SENTENCE_NL_RE, " ");
                if (s.indexOf("\n") >= 0 && s.indexOf("<") < 0 && colonLines === 0) {
                    const segs = s.split("\n");
                    let anyTooWide = false;
                    for (let i = 0; i < segs.length - 1; i++) {
                        if (segs[i].trim().length > 46) { anyTooWide = true; break; }
                    }
                    if (anyTooWide) {
                        s = segs.map(p => p.trim()).filter(p => p.length > 0).join(" ");
                    }
                }
            }
        }
    }
    return protectHyphensAndDashes(s);
}

export function hasCyrillic(s: string): boolean {
    let cnt = 0;
    for (let i = 0; i < s.length; i++) {
        const c = s.charCodeAt(i);
        if (c >= 0x0400 && c <= 0x04ff && ++cnt >= 2) return true;
    }
    return false;
}

const HAS_DIGIT_RE = /\d/;
const HAS_LETTER_RE = /[A-Za-zÀ-ɏЀ-ӿ぀-ヿ㐀-鿿Ａ-ｚ]/;
const LETTER_RE_G = /[A-Za-zÀ-ɏЀ-ӿ぀-ヿ㐀-鿿]/g;

export function hasLetters(s: string): boolean {
    return HAS_LETTER_RE.test(s);
}

function tokenWeight(t: string): number {
    return STOP_WORDS.has(t) ? 0.35 : (t.length >= 5 ? 1.5 : 1.0);
}

function isContentToken(t: string): boolean {
    return t.length >= 3 && !STOP_WORDS.has(t);
}

function reEscape(s: string): string {
    return s.replace(/[.*+?^${}()|[\]\\]/g, "\\$&");
}

const EMPTY_I32 = new Int32Array(0);

/** Hand fixes on top of any pack (survive pack regeneration). */
const UI_OVERRIDES: [string, string][] = [
    ["Challenge", "Перейти"], ["挑戦", "Перейти"], ["Attempt", "Перейти"],
    ["Play Story", "Смотреть сцену"], ["シナリオ再生", "Смотреть сцену"], ["Play Scenario", "Смотреть сцену"],
    ["Play Story\n", "Смотреть сцену\n"], ["シナリオ再生\n", "Смотреть сцену\n"], ["Play Scenario\n", "Смотреть сцену\n"],
];
function applyOverrides(ui: Map<string, string>): void {
    for (const k of Array.from(ui.keys()))
        if (/^[xX×]\s?\d+$/.test(k) || k === "2体" || k === "3体" || k === "4体") ui.delete(k);
    for (const [k, v] of UI_OVERRIDES) if (!ui.has(normalize(k)) || normalize(k) !== k) ui.set(normalize(k), v);
    for (const [k, v] of UI_OVERRIDES) ui.set(k, v); // exact keys win over normalized ones
}

export class RuStore {
    // --- story (memory-lean: no per-line objects / Sets) ---
    storyRu: string[] = [];
    private storyEn: string[] = [];
    private storyTok: Int32Array[] = [];
    private storyW: Float32Array = new Float32Array(0);
    private storyContent: Uint8Array = new Uint8Array(0);
    private tokenIds = new Map<string, number>();
    private tokW: number[] = [];
    private tokContent: boolean[] = [];
    private postings: number[][] = [];
    private indexPos = 0;
    private indexReady = false;

    /** normalized ja/en story line -> story idx */
    private exactToIdx = new Map<string, number>();
    /** normalized exactLines (names etc.) -> ru */
    private exactExtra = new Map<string, string>();
    /** normalized ru -> story idx */
    private ruToIdx = new Map<string, number>();

    names = new Map<string, string>();
    master = new Map<string, string>();
    ui = new Map<string, string>();
    uiFormatRules: FormatRule[] = [];

    private alignedCache = new Map<string, string>();
    private formatCache = new Map<string, string | null>();
    private cursor = -1;
    private lastMtime = 0;
    private loadedPath = "";

    revision = 0;

    constructor(private readonly externalDir: string, private readonly bundledGzPath: string) { }

    get storyCount(): number {
        return this.storyRu.length;
    }

    private resolveSource(): { path: string; gzip: boolean } | null {
        const extJson = `${this.externalDir}/ru_pack.json`;
        if (fs.exists(extJson)) return { path: extJson, gzip: false };
        const extGz = `${this.externalDir}/ru_pack.json.gz`;
        if (fs.exists(extGz)) return { path: extGz, gzip: true };
        if (fs.exists(this.bundledGzPath)) return { path: this.bundledGzPath, gzip: true };
        return null;
    }

    reloadIfChanged(): void {
        const src = this.resolveSource();
        if (!src) return;
        const st = fs.statFile(src.path);
        if (!st) return;
        if (src.path !== this.loadedPath || st.mtime !== this.lastMtime) {
            this.reload();
        }
    }

    reload(): void {
        const src = this.resolveSource();
        if (!src) {
            log.warn(`RuStore: pack not found in ${this.externalDir} or ${this.bundledGzPath}`);
            return;
        }
        const t0 = Date.now();
        try {
            const st = fs.statFile(src.path);
            this.loadedPath = src.path;
            this.lastMtime = st?.mtime ?? 0;

            let root: any = JSON.parse(src.gzip ? readGzippedText(src.path, this.externalDir) : File.readAllText(src.path));

            const ruArr: string[] = [];
            const enArr: string[] = [];
            const exactIdx = new Map<string, number>();
            const ruIdx = new Map<string, number>();

            if (Array.isArray(root.story)) {
                const list = root.story;
                for (let pos = 0; pos < list.length; pos++) {
                    const el = list[pos];
                    const ja: string = el.ja ?? "";
                    const en: string = el.en ?? "";
                    const ru: string = el.ru ?? "";
                    ruArr.push(ru);
                    enArr.push(en);
                    // first occurrence wins for exact keys (stable, deterministic)
                    if (ja) {
                        const nj = normalize(ja);
                        if (!exactIdx.has(nj)) exactIdx.set(nj, pos);
                    }
                    if (en) {
                        const ne = normalize(en);
                        if (!exactIdx.has(ne)) exactIdx.set(ne, pos);
                        const fe = flat(en);
                        if (fe !== ne && !exactIdx.has(fe)) exactIdx.set(fe, pos);
                    }
                    if (ru) ruIdx.set(normalize(ru), pos);
                }
            }

            const extra = new Map<string, string>();
            if (root.exactLines && typeof root.exactLines === "object") {
                for (const k in root.exactLines) {
                    const v = root.exactLines[k];
                    if (typeof v === "string") {
                        extra.set(normalize(k), v);
                        const fk = flat(k);
                        if (!extra.has(fk)) extra.set(fk, v);
                    }
                }
            }
            // official (developer-rewritten) EN lines pinned to story entries: {"en": idx}
            if (root.officialEn && typeof root.officialEn === "object") {
                for (const k in root.officialEn) {
                    const i = root.officialEn[k];
                    if (typeof i !== "number" || i < 0 || i >= ruArr.length) continue;
                    exactIdx.set(normalize(k), i);
                    exactIdx.set(flat(k), i);
                }
            }

            const loadDict = (obj: any): Map<string, string> => {
                const m = new Map<string, string>();
                if (!obj || typeof obj !== "object") return m;
                for (const k in obj) {
                    const v = obj[k];
                    if (typeof v !== "string") continue;
                    m.set(k, v);
                    const nk = normalize(k);
                    if (nk !== k && !m.has(nk)) m.set(nk, v);
                }
                return m;
            };

            const names = loadDict(root.names);
            const master = loadDict(root.master);
            const ui = loadDict(root.ui);
            applyOverrides(ui);
            this.names = names;
            this.master = master;
            this.ui = ui;
            this.uiFormatRules = this.buildFormatRules(root.uiFormats);
            root = null; // let the parsed JSON tree go

            this.storyRu = ruArr;
            this.storyEn = enArr;
            this.shortIdx = null;
            this.compactNames = null;
            this.exactToIdx = exactIdx;
            this.exactExtra = extra;
            this.ruToIdx = ruIdx;

            // token index is built lazily / in frame slices (see indexStep)
            this.tokenIds = new Map();
            this.tokW = [];
            this.tokContent = [];
            this.postings = [];
            this.storyTok = new Array(ruArr.length);
            this.storyW = new Float32Array(ruArr.length);
            this.storyContent = new Uint8Array(ruArr.length);
            this.indexPos = 0;
            this.indexReady = ruArr.length === 0;

            this.alignedCache.clear();
            this.formatCache.clear();
            this.cursor = -1;
            this.revision++;

            log.info(
                `Loaded ${src.path} in ${Date.now() - t0} ms: story=${ruArr.length}, names=${names.size}, master=${master.size}, ui=${ui.size}, uiFormats=${this.uiFormatRules.length}`
            );
        } catch (e) {
            log.errorOf("RuStore.reload", e);
        }
    }

    // ---------------- token index ----------------

    private tokenId(t: string, create: boolean): number {
        let id = this.tokenIds.get(t);
        if (id === undefined) {
            if (!create) return -1;
            id = this.tokW.length;
            this.tokenIds.set(t, id);
            this.tokW.push(tokenWeight(t));
            this.tokContent.push(isContentToken(t));
            this.postings.push([]);
        }
        return id;
    }

    private indexOne(pos: number): void {
        const en = this.storyEn[pos];
        const m = en ? en.toLowerCase().match(TOKEN_RE) : null;
        if (!m) {
            this.storyTok[pos] = EMPTY_I32;
            return;
        }
        const seen = new Set<number>();
        let w = 0, content = 0;
        for (const t of m) {
            const id = this.tokenId(t, true);
            if (seen.has(id)) continue;
            seen.add(id);
            w += this.tokW[id];
            if (this.tokContent[id]) {
                content++;
                this.postings[id].push(pos);
            }
        }
        const arr = Int32Array.from(seen);
        arr.sort();
        this.storyTok[pos] = arr;
        this.storyW[pos] = w;
        this.storyContent[pos] = Math.min(255, content);
    }

    /** Build part of the fuzzy index; returns true when done. Called from the frame ticker. */
    indexStep(budgetMs: number): boolean {
        if (this.indexReady) return true;
        const deadline = Date.now() + budgetMs;
        const n = this.storyEn.length;
        while (this.indexPos < n) {
            this.indexOne(this.indexPos++);
            if ((this.indexPos & 255) === 0 && Date.now() >= deadline) return false;
        }
        this.indexReady = true;
        this.storyEn = []; // English text no longer needed
        log.info(`RuStore: fuzzy index ready (${this.tokW.length} tokens)`);
        return true;
    }

    private ensureIndex(): void {
        if (!this.indexReady) this.indexStep(1e9);
    }

    private query(s: string): Query {
        const m = s ? s.toLowerCase().match(TOKEN_RE) : null;
        if (!m) return { ids: EMPTY_I32, unkW: 0, w: 0, content: 0 };
        const ids: number[] = [];
        const unk = new Set<string>();
        let w = 0, content = 0;
        for (const t of m) {
            const id = this.tokenIds.get(t);
            if (id === undefined) {
                if (unk.has(t)) continue;
                unk.add(t);
                const tw = tokenWeight(t);
                w += tw;
                if (isContentToken(t)) content++;
            } else if (ids.indexOf(id) < 0) {
                ids.push(id);
                w += this.tokW[id];
                if (this.tokContent[id]) content++;
            }
        }
        const arr = Int32Array.from(ids);
        arr.sort();
        let unkW = 0;
        for (const t of unk) unkW += tokenWeight(t);
        return { ids: arr, unkW, w, content };
    }

    private sim(q: Query, s: number): number {
        const b = this.storyTok[s];
        if (q.w === 0 || !b || b.length === 0) return 0;
        const a = q.ids;
        let i = 0, j = 0, wInter = 0;
        while (i < a.length && j < b.length) {
            const x = a[i], y = b[j];
            if (x === y) { wInter += this.tokW[x]; i++; j++; }
            else if (x < y) i++;
            else j++;
        }
        if (wInter === 0) return 0;
        return wInter / (q.w + this.storyW[s] - wInter);
    }

    // ---------------- UI formats ----------------

    private buildFormatRules(obj: any): FormatRule[] {
        if (!obj || typeof obj !== "object") return [];
        const weighted: { spec: number; rule: FormatRule }[] = [];
        const seen = new Set<string>();

        for (const rawKey in obj) {
            const val = obj[rawKey];
            if (typeof val !== "string" || !val) continue;
            const key = normalize(rawKey);
            if (!key || seen.has(key)) continue;
            PLACEHOLDER_RE.lastIndex = 0;
            if (!PLACEHOLDER_RE.test(key)) continue;
            seen.add(key);

            const stripped = key.replace(PLACEHOLDER_RE, "").trim();
            if (stripped.length < 3) continue;
            const letters = (stripped.match(LETTER_RE_G) ?? []).length;

            try {
                const argOrder: number[] = [];
                let pat = "^";
                let anchor = "";
                let last = 0;
                for (const m of key.matchAll(PLACEHOLDER_RE)) {
                    const lit = key.substring(last, m.index!);
                    if (lit.length > anchor.length) anchor = lit;
                    const after = key.charAt(m.index! + m[0].length);
                    const numeric = m[0].indexOf(":") >= 0 || /[A-Za-z%％]/.test(after);
                    // "{0}m {1}s", "{0:F1}" -> only numbers may be captured
                    pat += reEscape(lit) + (numeric ? "([-+]?[\\d.,:/ ]*\\d[\\d.,:/ ]*?)" : "(.+?)");
                    argOrder.push(parseInt(m[1], 10));
                    last = m.index! + m[0].length;
                }
                const tail = key.substring(last);
                if (tail.length > anchor.length) anchor = tail;
                pat += reEscape(tail) + "$";

                weighted.push({
                    spec: stripped.length,
                    rule: {
                        pattern: new RegExp(pat, "s"),
                        argOrder,
                        template: val,
                        anchor,
                        needDigits: letters < 10,
                    },
                });
            } catch { }
        }
        weighted.sort((a, b) => b.spec - a.spec);
        return weighted.map(w => w.rule);
    }

    translateUiFormat(norm: string): string | null {
        if (!norm || norm.length < 4 || this.uiFormatRules.length === 0) return null;
        if (NUMERIC_SHORT_RE.test(norm)) return null;
        const cached = this.formatCache.get(norm);
        if (cached !== undefined) return cached;

        let result: string | null = null;
        for (const rule of this.uiFormatRules) {
            if (rule.anchor.length > 0 && norm.indexOf(rule.anchor) < 0) continue;
            const m = rule.pattern.exec(norm);
            if (!m) continue;

            let ok = true;
            const caps: string[] = [];
            for (let gi = 1; gi < m.length; gi++) {
                let cap = m[gi];
                if (rule.needDigits && !HAS_DIGIT_RE.test(cap)) { ok = false; break; }
                if (cap.length >= 2 && cap.indexOf("<") < 0 && !NUMERIC_SHORT_RE.test(cap)) {
                    const tr = this.ui.get(cap) ?? this.master.get(cap) ?? this.names.get(cap);
                    if (tr !== undefined && tr !== cap) cap = tr;
                }
                caps.push(cap);
            }
            if (!ok) continue;

            result = rule.template.replace(PLACEHOLDER_RE, (whole, idxStr) => {
                const idx = parseInt(idxStr, 10);
                const g = rule.argOrder.indexOf(idx);
                return g >= 0 && g < caps.length ? caps[g] : whole;
            });
            break;
        }

        if (this.formatCache.size >= 8192) this.formatCache.clear();
        this.formatCache.set(norm, result);
        return result;
    }

    // ---------------- names ----------------

    translateName(s: string): string {
        if (!s) return s;
        const hit = this.names.get(s);
        if (hit !== undefined) return hit;
        const n = normalize(s);
        const hit2 = this.names.get(n);
        if (hit2 !== undefined) return hit2;

        if (/^all of /i.test(n)) {
            const tRu = this.names.get(n.substring(7).trim());
            if (tRu) return `Все из «${tRu}»`;
        }
        if (/ \(all\)$/i.test(n)) {
            const tRu = this.names.get(n.substring(0, n.length - 6).trim());
            if (tRu) return `Все из «${tRu}»`;
        }
        if (/'s voice$/i.test(n)) {
            const wRu = this.names.get(n.substring(0, n.length - 8).trim());
            if (wRu) return `Голос: ${wRu}`;
        }
        // official EN uses other words than the fan EN the pack was built from
        const loose = this.translateNameLoose(n);
        if (loose) return loose;
        if (n.indexOf("&") >= 0 || n.indexOf(",") >= 0) {
            const parts = n.split(/\s*(?:,\s*&\s*|&\s*|,\s*)\s*/);
            if (parts.length >= 2) {
                let allOk = true;
                for (let i = 0; i < parts.length; i++) {
                    const pRu = this.names.get(parts[i]);
                    if (pRu) parts[i] = pRu;
                    else { allOk = false; break; }
                }
                if (allOk) {
                    return parts.length === 2
                        ? `${parts[0]} и ${parts[1]}`
                        : parts.slice(0, -1).join(", ") + " и " + parts[parts.length - 1];
                }
            }
        }
        return s;
    }

    private static readonly NAME_SYNONYMS: [RegExp, string][] = [
        [/\bScalar\b/g, "Scala"], [/\bBuilding\b/g, "Campus"], [/\bSchool Building\b/g, "Campus"],
        [/\bHiiragi Building\b/g, "Hiiragi Campus"], [/\bGirl\b/g, "Student"], [/\bStudents\b/g, "Student"],
    ];

    private compactNames: Map<string, string> | null = null;
    private static compact(s: string): string { return s.toLowerCase().replace(/[^a-z0-9\u3040-\u30ff\u4e00-\u9fff]+/g, ""); }

    /** "In Scarlet" == "InScarlet", "Colorful-Bouquet" == "Colorful Bouquet" (only unambiguous keys). */
    private byCompact(n: string): string | null {
        if (!this.compactNames) {
            const m = new Map<string, string>(), dup = new Set<string>();
            this.names.forEach((v, k) => {
                if (k.indexOf("<") >= 0) return;
                const c = RuStore.compact(k);
                if (c.length < 4) return;
                const prev = m.get(c);
                if (prev !== undefined && prev !== v) dup.add(c); else m.set(c, v);
            });
            dup.forEach(c => m.delete(c));
            this.compactNames = m;
        }
        return this.compactNames.get(RuStore.compact(n)) ?? null;
    }

    private translateNameLoose(n: string): string | null {
        const cmp = this.byCompact(n);
        if (cmp) return cmp;
        const tryOne = (x: string): string | null => {
            const h = this.names.get(x);
            if (h !== undefined) return h;
            const m = /^(.*\S)\s+(\d+|[A-Z])$/.exec(x);
            if (m) {
                const b = this.names.get(m[1]);
                if (b !== undefined) return `${b} ${m[2]}`;
            }
            return null;
        };
        let v = n;
        for (const [re, rep] of RuStore.NAME_SYNONYMS) v = v.replace(re, rep);
        if (v !== n) { const r = tryOne(v); if (r) return r; }
        const m = /^(.*\S)\s+(\d+|[A-Z])$/.exec(n);
        if (m) { const b = this.names.get(m[1]); if (b !== undefined) return `${b} ${m[2]}`; }
        return null;
    }

    translateNameWithTags(s: string): string {
        if (!s) return s;
        const direct = this.translateName(s);
        if (direct !== s) return direct;
        if (s[0] === "<" && s[s.length - 1] === ">") {
            const gt = s.indexOf(">");
            const lt = s.lastIndexOf("<");
            if (gt > 0 && lt > gt + 1) {
                const inner = s.substring(gt + 1, lt);
                const tr = this.translateName(inner);
                if (tr !== inner) return s.substring(0, gt + 1) + tr + s.substring(lt);
            }
        }
        return s;
    }

    // ---------------- story ----------------

    private idxOf(norm: string): number | undefined {
        const i = this.exactToIdx.get(norm);
        return i !== undefined ? i : this.exactToIdx.get(flat(norm));
    }

    private extraOf(norm: string): string | undefined {
        const v = this.exactExtra.get(norm);
        return v !== undefined ? v : this.exactExtra.get(flat(norm));
    }

    private exactLookup(norm: string): string | undefined {
        const i = this.idxOf(norm);
        if (i !== undefined) return this.storyRu[i];
        return this.extraOf(norm);
    }

    private hasExact(norm: string): boolean {
        return this.idxOf(norm) !== undefined || this.extraOf(norm) !== undefined;
    }

    /** Exact-only lookup (no fuzzy guessing): story lines, exactLines, names, master, ui. */
    translateExact(raw: string): string {
        if (!raw || PUNCT_ONLY_RE.test(raw) || hasCyrillic(raw)) return raw;
        const norm = normalize(raw);
        const ex = this.exactLookup(norm);
        if (ex !== undefined) return ex;
        if (norm.length >= 4 && norm[0] === "(" && norm[norm.length - 1] === ")") {
            const inner = this.exactLookup(norm.substring(1, norm.length - 1).trim());
            if (inner !== undefined) return `(${inner})`;
        }
        const cached = this.alignedCache.get(norm);
        if (cached !== undefined) return cached;
        return this.names.get(norm) ?? this.master.get(norm) ?? this.ui.get(norm) ?? raw;
    }

    translateStory(raw: string): string {
        if (!raw || PUNCT_ONLY_RE.test(raw) || hasCyrillic(raw)) return raw;
        const norm = normalize(raw);

        const ei = this.idxOf(norm);
        if (ei !== undefined) {
            this.cursor = ei;
            return this.storyRu[ei];
        }
        const ex = this.extraOf(norm);
        if (ex !== undefined) return ex;

        if (norm.length >= 4 && norm[0] === "(" && norm[norm.length - 1] === ")") {
            const inner = this.exactLookup(norm.substring(1, norm.length - 1).trim());
            if (inner !== undefined) return `(${inner})`;
        }

        const cachedRu = this.alignedCache.get(norm);
        if (cachedRu !== undefined) return cachedRu;

        const nameRu = this.names.get(norm);
        if (nameRu !== undefined) return nameRu;

        if (this.storyRu.length === 0) return raw;
        this.ensureIndex();
        const q = this.query(norm);
        // Short lines ("Huh!?", "What...?") are far too ambiguous to guess by similarity.
        if (q.content < 2) return raw;

        let bestIdx = -1;
        let bestScore = 0;

        if (this.cursor >= 0) {
            const maxEnd = Math.min(this.storyRu.length - 1, this.cursor + 6);
            for (let i = this.cursor + 1; i <= maxEnd; i++) {
                const sim = this.sim(q, i);
                const bonus = i === this.cursor + 1 ? 0.10 : (i === this.cursor + 2 ? 0.05 : 0);
                const sc = sim + bonus;
                if (sim >= 0.22 && sc > bestScore) { bestScore = sc; bestIdx = i; }
            }
            if (bestIdx >= 0 && bestScore >= 0.32) {
                this.cursor = bestIdx;
                const ru = this.storyRu[bestIdx];
                this.remember(norm, q, ru);
                return ru;
            }
        }

        const maxPostings = q.content <= 5 ? 1500 : 250;
        const counts = new Map<number, number>();
        for (let i = 0; i < q.ids.length; i++) {
            const id = q.ids[i];
            if (!this.tokContent[id]) continue;
            const p = this.postings[id];
            if (p.length > maxPostings) continue;
            for (const idx of p) counts.set(idx, (counts.get(idx) ?? 0) + 1);
        }

        bestIdx = -1;
        bestScore = 0;
        let second = 0;
        for (const idx of counts.keys()) {
            const sim = this.sim(q, idx);
            if (sim > bestScore) { second = bestScore; bestScore = sim; bestIdx = idx; }
            else if (sim > second) second = sim;
        }
        // must be clearly better than the runner-up, otherwise we would just pick a random similar line
        if (bestIdx >= 0 && bestScore >= 0.42 && bestScore - second >= 0.06) {
            this.cursor = bestIdx;
            const ru = this.storyRu[bestIdx];
            this.remember(norm, q, ru);
            return ru;
        }
        return raw;
    }

    private shortIdx: Map<string, Map<string, number>> | null = null;

    private buildShortIdx(): Map<string, Map<string, number>> {
        const votes = new Map<string, Map<string, number>>();
        const add = (en: string, ru: string) => {
            if (!en || !ru) return;
            const k = shortKey(en);
            if (!k) return;
            let m = votes.get(k);
            if (!m) { m = new Map(); votes.set(k, m); }
            m.set(ru, (m.get(ru) ?? 0) + 1);
        };
        for (let i = 0; i < this.storyEn.length; i++) add(this.storyEn[i], this.storyRu[i]);
        this.exactExtra.forEach((v, k) => { if (/[a-z]/i.test(k) && !/[\u3040-\u30ff\u4e00-\u9fff]/.test(k)) add(k, v); });
        log.info(`RuStore: short-line index ${votes.size} keys`);
        return votes;
    }

    /** Last resort for short interjections the fuzzy aligner refuses to guess ("W-what!?", "Hyah?!"). */
    translateShort(raw: string): string | null {
        const k = shortKey(normalize(raw));
        if (!k) return null;
        if (!this.shortIdx) this.shortIdx = this.buildShortIdx();
        const m = this.shortIdx.get(k);
        if (!m) return null;
        // same ending ("?!", "...", "—"), same stutter, same leading "..." win over raw frequency
        const ec = endClass(raw), st = /\b([A-Za-z]{1,3})-\1/i.test(raw), lead = /^\s*(\.\.\.|…)/.test(raw);
        let best: string | null = null, bs = -1;
        m.forEach((c, ru) => {
            const sc = c + (endClass(ru) === ec ? 3 : 0)
                + (/(^|[\s.…—"«])([А-ЯЁа-яё]{1,2})-\2/i.test(ru) === st ? 2 : 0)
                + (/^\s*(\.\.\.|…)/.test(ru) === lead ? 2 : 0)
                + (ru.length <= raw.length * 2 + 6 ? 1 : 0);
            if (sc > bs) { bs = sc; best = ru; }
        });
        return best;
    }

    private remember(norm: string, q: Query, ru: string): void {
        if (q.content < 3) return; // never globally cache ambiguous short lines
        if (this.alignedCache.size >= 20000) this.alignedCache.clear();
        this.alignedCache.set(norm, ru);
    }

    /** Whole-scene alignment: votes -> band -> monotonic DP chain -> verified gap filling. */
    alignScene(rawLines: string[]): {
        results: (string | null)[];
        anchors: number;
        gapFilled: number;
        delta: number;
    } {
        const n = rawLines.length;
        const results: (string | null)[] = new Array(n).fill(null);
        if (n === 0 || this.storyRu.length === 0)
            return { results, anchors: 0, gapFilled: 0, delta: -1 };
        this.ensureIndex();
        const S = this.storyRu.length;

        const norms = rawLines.map(s => normalize(s ?? ""));
        const qs = norms.map(s => this.query(s));
        const isRu = norms.map(s => hasCyrillic(s));
        const punct = norms.map(s => !s || PUNCT_ONLY_RE.test(s));

        const deltaScore = new Map<number, number>();
        const deltaHits = new Map<number, Set<number>>();
        const addVote = (lineIdx: number, sIdx: number, w: number) => {
            const d = sIdx - lineIdx;
            for (let off = -1; off <= 1; off++) {
                const key = d + off;
                deltaScore.set(key, (deltaScore.get(key) ?? 0) + (off === 0 ? w : w * 0.45));
                if (off === 0) {
                    let set = deltaHits.get(key);
                    if (!set) { set = new Set(); deltaHits.set(key, set); }
                    set.add(lineIdx);
                }
            }
        };

        for (let k = 0; k < n; k++) {
            if (punct[k]) continue;
            const norm = norms[k];
            if (isRu[k]) {
                const ri = this.ruToIdx.get(norm);
                if (ri !== undefined) addVote(k, ri, 1.2);
                continue;
            }
            const ei = this.idxOf(norm);
            if (ei !== undefined) { addVote(k, ei, 1.2); continue; }
            const q = qs[k];
            if (q.ids.length === 0) continue;

            const cand: number[][] = [];
            for (let i = 0; i < q.ids.length; i++) {
                const id = q.ids[i];
                if (!this.tokContent[id]) continue;
                const p = this.postings[id];
                if (p.length <= 2000) cand.push(p);
            }
            cand.sort((a, b) => a.length - b.length);
            const counts = new Map<number, number>();
            const take = Math.min(5, cand.length);
            for (let ti = 0; ti < take; ti++) for (const idx of cand[ti]) counts.set(idx, (counts.get(idx) ?? 0) + 1);

            let best1 = -1, best2 = -1, s1 = 0, s2 = 0;
            for (const idx of counts.keys()) {
                const sim = this.sim(q, idx);
                if (sim > s1) { s2 = s1; best2 = best1; s1 = sim; best1 = idx; }
                else if (sim > s2) { s2 = sim; best2 = idx; }
            }
            const minVoteSim = q.content <= 1 ? 0.55 : 0.28;
            if (best1 >= 0 && s1 >= minVoteSim) addVote(k, best1, s1);
            if (best2 >= 0 && s2 >= Math.max(minVoteSim, 0.32)) addVote(k, best2, s2 * 0.7);
        }

        let bestD = -999999, bestBandScore = 0, bestBandHits = 0;
        const bandRadius = Math.max(6, Math.min(32, Math.floor(n / 4)));
        for (const key of deltaScore.keys()) {
            let bScore = 0;
            const hitLines = new Set<number>();
            for (let off = -bandRadius; off <= bandRadius; off++) {
                const sc = deltaScore.get(key + off);
                if (sc !== undefined) bScore += sc;
                const hs = deltaHits.get(key + off);
                if (hs) for (const li of hs) hitLines.add(li);
            }
            if (bScore > bestBandScore) { bestBandScore = bScore; bestD = key; bestBandHits = hitLines.size; }
        }

        const minRequiredHits = n <= 4 ? 1 : Math.max(2, Math.min(6, Math.floor(n / 20)));
        if (bestD === -999999 || bestBandHits < minRequiredHits || (bestBandHits === 1 && bestBandScore < 0.60))
            return { results, anchors: 0, gapFilled: 0, delta: -1 };

        const margin = Math.max(24, Math.floor(n / 3));
        const winStart = Math.max(0, bestD - margin);
        const winEnd = Math.min(S - 1, bestD + n + margin);
        if (winEnd < winStart) return { results, anchors: 0, gapFilled: 0, delta: bestD };

        // similarity cache for (k, s) inside the window
        const simCache = new Map<number, number>();
        const simAt = (k: number, s: number): number => {
            if (s < 0 || s >= S || punct[k]) return 0;
            const key = k * 1048576 + (s - winStart + 4096);
            let v = simCache.get(key);
            if (v !== undefined) return v;
            if (isRu[k]) v = this.ruToIdx.get(norms[k]) === s ? 1 : 0;
            else if (this.idxOf(norms[k]) === s) v = 1;
            else v = this.sim(qs[k], s);
            simCache.set(key, v);
            return v;
        };

        const candsS: number[][] = new Array(n);
        const candsSim: number[][] = new Array(n);
        for (let k = 0; k < n; k++) {
            candsS[k] = [];
            candsSim[k] = [];
            if (punct[k]) continue;
            const lo = Math.max(winStart, bestD + k - margin);
            const hi = Math.min(winEnd, bestD + k + margin);
            const minSim = qs[k].content <= 1 ? 0.55 : 0.22;
            const pairs: { sim: number; s: number }[] = [];
            for (let s = lo; s <= hi; s++) {
                const sim = simAt(k, s);
                if (sim >= minSim) pairs.push({ sim, s });
            }
            if (pairs.length > 0) {
                pairs.sort((a, b) => b.sim - a.sim);
                const keep = Math.min(4, pairs.length);
                for (let i = 0; i < keep; i++) { candsS[k].push(pairs[i].s); candsSim[k].push(pairs[i].sim); }
            }
        }

        const dpScore: Float64Array[] = new Array(n);
        const dpPrevK: Int32Array[] = new Array(n);
        const dpPrevC: Int32Array[] = new Array(n);
        for (let k = 0; k < n; k++) {
            const m = candsS[k].length;
            dpScore[k] = new Float64Array(m);
            dpPrevK[k] = new Int32Array(m).fill(-1);
            dpPrevC[k] = new Int32Array(m).fill(-1);
        }
        for (let k = 0; k < n; k++) {
            const m = candsS[k].length;
            if (m === 0) continue;
            const pStop = Math.max(-1, k - 35);
            for (let ci = 0; ci < m; ci++) {
                const s = candsS[k][ci];
                const sm = candsSim[k][ci];
                let bestPrev = 0, bestPK = -1, bestPC = -1;
                for (let p = k - 1; p > pStop; p--) {
                    const pm = candsS[p].length;
                    for (let pi = 0; pi < pm; pi++) {
                        const ps = candsS[p][pi];
                        if (ps < s) {
                            const dk = k - p;
                            const ds = s - ps;
                            const pen = ds <= dk ? (dk - ds) * 0.035 : (ds - dk) * 0.12;
                            const bonus = (dk === ds && dk <= 4) ? 0.10 : (Math.abs(dk - ds) === 1 && dk <= 5 ? 0.05 : 0);
                            const cand = dpScore[p][pi] + bonus - pen;
                            if (cand > bestPrev) { bestPrev = cand; bestPK = p; bestPC = pi; }
                        }
                    }
                }
                dpScore[k][ci] = bestPrev + sm;
                dpPrevK[k][ci] = bestPK;
                dpPrevC[k][ci] = bestPC;
            }
        }

        let endK = -1, endC = -1, maxChain = 0;
        for (let k = 0; k < n; k++)
            for (let ci = 0; ci < candsS[k].length; ci++)
                if (dpScore[k][ci] > maxChain) { maxChain = dpScore[k][ci]; endK = k; endC = ci; }
        if (endK < 0) return { results, anchors: 0, gapFilled: 0, delta: bestD };

        const lineAnchors: { k: number; s: number }[] = [];
        for (let ck = endK, cc = endC; ck >= 0 && cc >= 0;) {
            lineAnchors.push({ k: ck, s: candsS[ck][cc] });
            const nk = dpPrevK[ck][cc];
            const nc = dpPrevC[ck][cc];
            ck = nk;
            cc = nc;
        }
        lineAnchors.reverse();

        // Drop weak isolated anchors: a non-exact anchor whose neighbours in the chain are far away
        // (in both line and story distance) is usually a coincidental word overlap.
        const strong = (a: { k: number; s: number }) => simAt(a.k, a.s) >= 0.999;
        const filtered = lineAnchors.filter((a, i) => {
            if (strong(a) || simAt(a.k, a.s) >= 0.45) return true;
            const prev = lineAnchors[i - 1], next = lineAnchors[i + 1];
            const okPrev = prev && Math.abs((a.k - prev.k) - (a.s - prev.s)) <= 2;
            const okNext = next && Math.abs((next.k - a.k) - (next.s - a.s)) <= 2;
            return okPrev || okNext;
        });
        if (filtered.length === 0) return { results, anchors: 0, gapFilled: 0, delta: bestD };

        const assigned = new Int32Array(n).fill(-1);
        let anchors = 0, gapFilled = 0;
        for (const a of filtered) { assigned[a.k] = a.s; anchors++; }

        const isExactOrPunct = (k: number): boolean => {
            const nm = norms[k];
            if (punct[k]) return true;
            if (this.hasExact(nm)) return true;
            if (nm.length >= 4 && nm[0] === "(" && nm[nm.length - 1] === ")" && this.hasExact(nm.substring(1, nm.length - 1).trim()))
                return true;
            if (/^%username[a-z]*%[\?\!\.]*$/i.test(nm)) return true;
            return false;
        };
        const short = (k: number) => qs[k].content <= 1;

        /**
         * Global sequence alignment (Needleman-Wunsch) of lines ks[] to story range [sLo, sHi].
         * The pack is a JA->text dictionary, so repeated JA lines exist only once: the official scene
         * usually has a few MORE lines than the pack block. Lines keep their order; similarity decides
         * where the skips go. Unverifiable pairs are accepted only when the counts are close.
         * mode: 0 = both ends fixed (between anchors), 1 = tail (free end), -1 = head (free start)
         */
        const alignRange = (ks: number[], sLo: number, sHi: number, mode: number): void => {
            const L = ks.length;
            sLo = Math.max(0, sLo);
            sHi = Math.min(S - 1, sHi);
            const M = sHi - sLo + 1;
            if (L === 0 || M <= 0) return;
            const GAP = -0.22;
            const W = M + 1;
            const dp = new Float64Array((L + 1) * W);
            const mv = new Int8Array((L + 1) * W); // 0 diag, 1 skip line, 2 skip story
            for (let i = 1; i <= L; i++) { dp[i * W] = dp[(i - 1) * W] + GAP; mv[i * W] = 1; }
            for (let j = 1; j <= M; j++) { dp[j] = mode === -1 ? 0 : dp[j - 1] + GAP; mv[j] = 2; }
            const sc = (k: number, s: number): number => {
                const v = simAt(k, s);
                return short(k) ? (v >= 0.55 ? v : 0.02) : v - 0.04;
            };
            for (let i = 1; i <= L; i++) {
                for (let j = 1; j <= M; j++) {
                    const sk2Cost = (mode === 1 && i === L) ? 0 : GAP; // tail: unused story after last line is free
                    let best = dp[(i - 1) * W + j - 1] + sc(ks[i - 1], sLo + j - 1), bm = 0;
                    const a1 = dp[(i - 1) * W + j] + GAP;
                    if (a1 > best) { best = a1; bm = 1; }
                    const a2 = dp[i * W + j - 1] + sk2Cost;
                    if (a2 > best) { best = a2; bm = 2; }
                    dp[i * W + j] = best;
                    mv[i * W + j] = bm;
                }
            }
            const pairs: { k: number; s: number; v: number }[] = [];
            for (let i = L, j = M; i > 0 && j > 0;) {
                const bm = mv[i * W + j];
                if (bm === 0) { pairs.push({ k: ks[i - 1], s: sLo + j - 1, v: simAt(ks[i - 1], sLo + j - 1) }); i--; j--; }
                else if (bm === 1) i--;
                else j--;
            }
            pairs.reverse();
            if (pairs.length === 0) return;
            // How trustworthy is the positional structure here?
            const diff = Math.abs(L - M);
            const close = mode === 0 ? diff <= Math.max(2, Math.ceil(L * 0.25)) : true;
            let verified = 0;
            for (const p of pairs) if (p.v >= 0.15) verified++;
            const ratio = verified / pairs.length;
            // head/tail: drop unverified pairs beyond the last verified one (+1 short line of slack)
            let lo = 0, hi = pairs.length - 1;
            if (mode !== 0) {
                const ok = (p: { k: number; v: number }) => p.v >= (short(p.k) ? 0.55 : 0.15);
                if (mode === 1) {
                    let last = -1;
                    for (let i = 0; i < pairs.length; i++) if (ok(pairs[i])) last = i;
                    // contiguous unverified run right after the anchor is fine if the structure is 1:1
                    hi = last >= 0 ? Math.min(pairs.length - 1, last + 1) : Math.min(pairs.length - 1, 1);
                } else {
                    let first = pairs.length;
                    for (let i = pairs.length - 1; i >= 0; i--) if (ok(pairs[i])) first = i;
                    lo = first < pairs.length ? Math.max(0, first - 1) : Math.max(0, pairs.length - 2);
                }
            }
            for (let i = lo; i <= hi; i++) {
                const p = pairs[i];
                const good = p.v >= (short(p.k) ? 0.55 : 0.12);
                if (good || (close && ratio >= 0.25) || (close && pairs.length <= 3)) {
                    assigned[p.k] = p.s;
                    gapFilled++;
                }
            }
        };

        for (let a = 0; a < filtered.length - 1; a++) {
            const { k: k1, s: s1 } = filtered[a];
            const { k: k2, s: s2 } = filtered[a + 1];
            const dk = k2 - k1, ds = s2 - s1;
            if (dk <= 1 || ds <= 1) continue;
            const remK: number[] = [];
            for (let k = k1 + 1; k < k2; k++) if (!isExactOrPunct(k)) remK.push(k);
            if (remK.length === 0) continue;
            if (dk === ds && remK.length === dk - 1) {
                for (let k = k1 + 1; k < k2; k++) { assigned[k] = s1 + (k - k1); gapFilled++; }
            } else if (remK.length === ds - 1) {
                for (let r = 0; r < remK.length; r++) { assigned[remK[r]] = s1 + 1 + r; gapFilled++; }
            } else {
                alignRange(remK, s1 + 1, s2 - 1, 0);
            }
        }

        // head / tail
        const first = filtered[0];
        const lastA = filtered[filtered.length - 1];
        const headK: number[] = [];
        for (let k = 0; k < first.k; k++) if (!isExactOrPunct(k)) headK.push(k);
        if (headK.length > 0) alignRange(headK, first.s - headK.length - 3, first.s - 1, -1);
        const tailK: number[] = [];
        for (let k = lastA.k + 1; k < n; k++) if (!isExactOrPunct(k)) tailK.push(k);
        if (tailK.length > 0) alignRange(tailK, lastA.s + 1, lastA.s + tailK.length + 3, 1);

        // Repeated lines: the pack (a JA->text dictionary) keeps a repeated JA line only once, so a repeat in
        // the scene has no block position of its own. Reuse the translation of the same/similar line here.
        const qq = (a: Query, b: Query): number => {
            let i = 0, j = 0, wi = 0;
            while (i < a.ids.length && j < b.ids.length) {
                const x = a.ids[i], y = b.ids[j];
                if (x === y) { wi += this.tokW[x]; i++; j++; } else if (x < y) i++; else j++;
            }
            return wi === 0 ? 0 : wi / (a.w + b.w - wi);
        };
        for (let k = 0; k < n; k++) {
            if (assigned[k] >= 0 || punct[k] || isRu[k] || isExactOrPunct(k)) continue;
            let best = -1, bestV = 0;
            for (let k2 = 0; k2 < n; k2++) {
                if (k2 === k || assigned[k2] < 0) continue;
                if (norms[k2] === norms[k]) { best = k2; bestV = 1; break; }
                if (short(k)) continue;
                const v = qq(qs[k], qs[k2]);
                if (v > bestV) { bestV = v; best = k2; }
            }
            if (best >= 0 && bestV >= 0.5) { assigned[k] = assigned[best]; gapFilled++; }
        }

        for (let k = 0; k < n; k++) {
            const s = assigned[k];
            if (s >= 0 && s < S) {
                const ru = this.storyRu[s];
                results[k] = ru;
                if (norms[k] && !isRu[k]) this.remember(norms[k], qs[k], ru);
                this.cursor = s;
            }
        }
        return { results, anchors, gapFilled, delta: bestD };
    }
}
