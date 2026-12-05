// Direct port of SpriteFix.cs for Android Unity 6 IL2CPP:
// Unzips bundled Russian PNG sprites + dc_signatures.json from lib/arm64-v8a/libggxru-sprites.so
// (lazy Texture2D/Sprite creation on first match to save mobile RAM & boot time)
// + 32x16 -> 4x4 sRGB DirectCache banner fingerprint matcher.
import { unzipSync } from "fflate/browser";
import { ctx } from "./ctx.js";
import * as fs from "./fs.js";
import { alive, arrAt, arrLen, bound, classChecker, cls, fieldOffset, findMethod, iid, nameOf, nativeMethod, tryCls } from "./game.js";
import * as log from "./log.js";

interface DcSig {
    key: string;
    w: number;
    h: number;
    rgb: number[];
}

interface SpriteEntry {
    tex: Il2Cpp.Object;
    spr: Il2Cpp.Object;
}
interface PinnedEntry {
    tex: Il2Cpp.GCHandle; // strong GC handles: the managed wrappers can never be collected/moved under us
    spr: Il2Cpp.GCHandle;
}

const HIDE_AND_DONT_SAVE = 61;
const TEXTURE_FORMAT_RGBA32 = 4;

const rawPngs = new Map<string, Uint8Array>(); // lowercase key -> PNG bytes
const loaded = new Map<string, PinnedEntry>();
const dcMatchCache = new Map<number, string | null>();
const dcSigs: DcSig[] = [];
const dcDims = new Set<string>();
let archiveLoaded = false;

function dontDestroy(obj: Il2Cpp.Object): void {
    try {
        obj.method("set_hideFlags", 1).invoke(HIDE_AND_DONT_SAVE as any);
        cls("UnityEngine.CoreModule", "UnityEngine.Object").method("DontDestroyOnLoad", 1).invoke(obj);
    } catch { }
}

function ensureArchive(): void {
    if (archiveLoaded) return;
    archiveLoaded = true;
    const src = `${ctx.libDir}/libggxru-sprites.so`;
    if (!fs.exists(src)) {
        log.warn(`SpriteFix: ${src} not found, skipping sprite replacement.`);
        return;
    }
    try {
        const files = unzipSync(fs.readAllBytes(src));
        for (const [fname, bytes] of Object.entries(files)) {
            const base = fname.includes("/") ? fname.substring(fname.lastIndexOf("/") + 1) : fname;
            if (base.toLowerCase().endsWith(".png")) {
                const key = base.substring(0, base.length - 4).toLowerCase();
                rawPngs.set(key, bytes);
            } else if (base.toLowerCase() === "dc_signatures.json") {
                try {
                    let s = "";
                    for (let i = 0; i < bytes.length; i++) s += String.fromCharCode(bytes[i]);
                    const arr = JSON.parse(s);
                    if (Array.isArray(arr)) {
                        for (const el of arr) {
                            if (el && typeof el.key === "string" && Array.isArray(el.rgb) && el.rgb.length === 48) {
                                dcSigs.push({ key: el.key.toLowerCase(), w: el.w, h: el.h, rgb: el.rgb });
                                dcDims.add(`${el.w}x${el.h}`);
                            }
                        }
                    }
                } catch (e) {
                    log.warn(`SpriteFix dc_signatures parse failed: ${e}`);
                }
            }
        }
        log.info(`SpriteFix: indexed ${rawPngs.size} Russian PNG sprite(s) + ${dcSigs.length} DirectCache sig(s)`);
    } catch (e) {
        log.errorOf("SpriteFix.ensureArchive", e);
    }
}

let loggedMethods = false;

function getOrCreate(keyLower: string): SpriteEntry | null {
    const existing = loaded.get(keyLower);
    if (existing) {
        const tex = existing.tex.target, spr = existing.spr.target;
        if (tex && spr && !tex.isNull() && !spr.isNull() && alive(tex.handle) && alive(spr.handle)) return { tex, spr };
        loaded.delete(keyLower);
    }
    const png = rawPngs.get(keyLower);
    if (!png) return null;

    try {
        const tex2dCls = cls("UnityEngine.CoreModule", "UnityEngine.Texture2D");
        const ctor =
            findMethod(tex2dCls, ".ctor", ["System.Int32", "System.Int32", "UnityEngine.TextureFormat", "System.Boolean"])
            ?? findMethod(tex2dCls, ".ctor", ["System.Int32", "System.Int32"]);
        if (!ctor) {
            log.warn(`SpriteFix: Texture2D..ctor not found!`);
            return null;
        }
        const tex = tex2dCls.alloc();
        if (ctor.parameterCount === 4) {
            bound(ctor, tex).invoke(2 as any, 2 as any, TEXTURE_FORMAT_RGBA32 as any, false as any);
        } else {
            bound(ctor, tex).invoke(2 as any, 2 as any);
        }
        tex.method("set_name", 1).invoke(Il2Cpp.string("ru_" + keyLower));
        dontDestroy(tex);

        const byteCls = Il2Cpp.corlib.class("System.Byte");
        const ilBytes = Il2Cpp.array<number>(byteCls, png.length);
        const dataPtr = ilBytes.handle.add(32); // Il2CppArray data offset on arm64
        dataPtr.writeByteArray(png.buffer.slice(png.byteOffset, png.byteOffset + png.byteLength) as ArrayBuffer);

        const imgConv = cls("UnityEngine.ImageConversionModule", "UnityEngine.ImageConversion");
        const loadM3 = findMethod<boolean>(imgConv, "LoadImage", ["UnityEngine.Texture2D", "System.Byte[]", "System.Boolean"]);
        const loadM2 = findMethod<boolean>(imgConv, "LoadImage", ["UnityEngine.Texture2D", "System.Byte[]"]);
        let ok = false;
        if (loadM3) ok = loadM3.invoke(tex, ilBytes, false as any);
        else if (loadM2) ok = loadM2.invoke(tex, ilBytes);
        else {
            log.warn(`SpriteFix: ImageConversion.LoadImage not found! methods=${imgConv.methods.map(m => m.name + "/" + m.parameterCount).join(",")}`);
            return null;
        }
        if (!ok) {
            log.warn(`SpriteFix: LoadImage returned false for ${keyLower}`);
            return null;
        }

        const w = tex.method<number>("get_width").invoke();
        const h = tex.method<number>("get_height").invoke();

        const rectCls = cls("UnityEngine.CoreModule", "UnityEngine.Rect");
        const rect = rectCls.alloc().unbox();
        rect.method(".ctor", 4).invoke(0 as any, 0 as any, w as any, h as any);

        const vec2Cls = cls("UnityEngine.CoreModule", "UnityEngine.Vector2");
        const pivot = vec2Cls.alloc().unbox();
        pivot.method(".ctor", 2).invoke(0.5 as any, 0.5 as any);

        const sprCls = cls("UnityEngine.CoreModule", "UnityEngine.Sprite");
        const createSpr4 = findMethod<Il2Cpp.Object>(sprCls, "Create", [
            "UnityEngine.Texture2D", "UnityEngine.Rect", "UnityEngine.Vector2", "System.Single",
        ]);
        const createSpr3 = findMethod<Il2Cpp.Object>(sprCls, "Create", [
            "UnityEngine.Texture2D", "UnityEngine.Rect", "UnityEngine.Vector2",
        ]);
        const createSpr5 = findMethod<Il2Cpp.Object>(sprCls, "Create", [
            "UnityEngine.Texture2D", "UnityEngine.Rect", "UnityEngine.Vector2", "System.Single", "System.UInt32",
        ]);
        let spr: Il2Cpp.Object | null = null;
        if (createSpr4) spr = createSpr4.invoke(tex, rect, pivot, 100 as any);
        else if (createSpr3) spr = createSpr3.invoke(tex, rect, pivot);
        else if (createSpr5) spr = createSpr5.invoke(tex, rect, pivot, 100 as any, 0 as any);
        else {
            if (!loggedMethods) {
                loggedMethods = true;
                const sigs = sprCls.methods.filter(m => m.name === "Create").map(m => `Create(${m.parameters.map(p => p.type.name).join(",")})`);
                log.warn(`SpriteFix: Sprite.Create overload not found! Available: ${sigs.join(" | ")}`);
            }
            return null;
        }
        if (!spr || spr.isNull()) {
            log.warn(`SpriteFix: Sprite.Create returned null for ${keyLower} (${w}x${h})`);
            return null;
        }
        spr.method("set_name", 1).invoke(Il2Cpp.string("ru_" + keyLower));
        dontDestroy(spr);

        const entry = { tex, spr };
        loaded.set(keyLower, { tex: tex.ref(false), spr: spr.ref(false) });
        log.info(`SpriteFix: created RU sprite '${keyLower}' (${w}x${h})`);
        return entry;
    } catch (e) {
        log.errorOf(`SpriteFix.getOrCreate(${keyLower})`, e);
        return null;
    }
}

function resolveKey(rawName: string | null): string | null {
    if (!rawName || rawName.startsWith("ru_")) return null;
    ensureArchive();
    if (rawPngs.size === 0) return null;

    let low = rawName.toLowerCase();
    if (rawPngs.has(low)) return low;

    if (low.endsWith("(clone)")) low = low.substring(0, low.length - 7).trim();
    if (low.endsWith("_0")) low = low.substring(0, low.length - 2);
    if (rawPngs.has(low)) return low;

    if (low.endsWith("_en")) {
        const base = low.substring(0, low.length - 3);
        if (rawPngs.has(base)) return base;
    }

    if (!low.includes("logo") && !low.includes("mark") && !low.includes("weak") && !low.includes("week") && !low.includes("_bg")
        && (low.includes("start_caution") || low.includes("game_caution") || low.includes("caution_rated")
            || low.includes("disclaimer") || low === "caution" || low === "caution_en")) {
        if (rawPngs.has("img_game_caution")) return "img_game_caution";
    }
    return null;
}

function isInsideMissionUi(tr: Il2Cpp.Object | null): boolean {
    let t = tr;
    for (let depth = 0; depth < 12 && t && !t.isNull(); depth++) {
        const n = nameOf(t).toLowerCase();
        if (n.includes("sevendays") || n.includes("gradual") || n.includes("mission")) return true;
        t = t.method<Il2Cpp.Object>("get_parent").invoke();
    }
    return false;
}

function sample4x4(tex: Il2Cpp.Object): Uint8Array | null {
    try {
        const sw = 32, sh = 16;
        const rtCls = cls("UnityEngine.CoreModule", "UnityEngine.RenderTexture");
        const getTemp = findMethod<Il2Cpp.Object>(rtCls, "GetTemporary", [
            "System.Int32", "System.Int32", "System.Int32",
            "UnityEngine.RenderTextureFormat", "UnityEngine.RenderTextureReadWrite",
        ]);
        if (!getTemp) return null;
        // ARGB32 = 0, sRGB = 2
        const rt = getTemp.invoke(sw as any, sh as any, 0 as any, 0 as any, 2 as any);
        const prev = rtCls.method<Il2Cpp.Object>("get_active").invoke();

        const gfxCls = cls("UnityEngine.CoreModule", "UnityEngine.Graphics");
        const blit = findMethod(gfxCls, "Blit", ["UnityEngine.Texture", "UnityEngine.RenderTexture"]);
        if (!blit) {
            rtCls.method("ReleaseTemporary", 1).invoke(rt);
            return null;
        }
        blit.invoke(tex, rt);
        rtCls.method("set_active", 1).invoke(rt);

        const tex2dCls = cls("UnityEngine.CoreModule", "UnityEngine.Texture2D");
        const ctor = findMethod(tex2dCls, ".ctor", ["System.Int32", "System.Int32", "UnityEngine.TextureFormat", "System.Boolean"])!;
        const tmp = tex2dCls.alloc();
        bound(ctor, tmp).invoke(sw as any, sh as any, TEXTURE_FORMAT_RGBA32 as any, false as any);

        const rectCls = cls("UnityEngine.CoreModule", "UnityEngine.Rect");
        const rect = rectCls.alloc().unbox();
        rect.method(".ctor", 4).invoke(0 as any, 0 as any, sw as any, sh as any);

        const readPx = findMethod(tex2dCls, "ReadPixels", ["UnityEngine.Rect", "System.Int32", "System.Int32"]);
        bound(readPx!, tmp).invoke(rect, 0 as any, 0 as any);
        tmp.method("Apply", 2).invoke(false as any, false as any);

        rtCls.method("set_active", 1).invoke(prev);
        rtCls.method("ReleaseTemporary", 1).invoke(rt);

        const rawBytes = tmp.method<Il2Cpp.Array<number>>("GetRawTextureData").invoke();
        const dataPtr = rawBytes.handle.add(32);
        const src = new Uint8Array(dataPtr.readByteArray(sw * sh * 4)!);
        cls("UnityEngine.CoreModule", "UnityEngine.Object").method("Destroy", 1).invoke(tmp);

        const out4 = new Uint8Array(16 * 4);
        for (let by = 0; by < 4; by++) {
            for (let bx = 0; bx < 4; bx++) {
                let r = 0, g = 0, b = 0, a = 0;
                for (let dy = 0; dy < 4; dy++) {
                    const rowOff = ((by * 4 + dy) * sw + bx * 8) * 4;
                    for (let dx = 0; dx < 8; dx++) {
                        const off = rowOff + dx * 4;
                        r += src[off]; g += src[off + 1]; b += src[off + 2]; a += src[off + 3];
                    }
                }
                const oi = (by * 4 + bx) * 4;
                out4[oi] = (r / 32) | 0;
                out4[oi + 1] = (g / 32) | 0;
                out4[oi + 2] = (b / 32) | 0;
                out4[oi + 3] = (a / 32) | 0;
            }
        }
        return out4;
    } catch {
        return null;
    }
}

function matchDirectCache(tex: Il2Cpp.Object, host: Il2Cpp.Object | null): string | null {
    if (!tex || tex.isNull()) return null;
    if (nameOf(tex).startsWith("ru_")) return null;
    const w = tex.method<number>("get_width").invoke();
    const h = tex.method<number>("get_height").invoke();
    const is7Day = w === 576 && h === 912;
    const isSig = dcDims.has(`${w}x${h}`);
    if (!is7Day && !isSig) return null;

    const id = tex.method<number>("GetInstanceID").invoke();
    if (dcMatchCache.has(id)) return dcMatchCache.get(id)!;

    let key: string | null = null;
    if (is7Day) {
        if (host && !host.isNull() && !isInsideMissionUi(host)) return null;
        const px = sample4x4(tex);
        if (px) {
            let sumRB = 0, cnt = 0;
            for (let i = 0; i < 16; i++) {
                if (px[i * 4 + 3] < 16) continue;
                sumRB += px[i * 4] - px[i * 4 + 2];
                cnt++;
            }
            const avgRB = cnt > 0 ? sumRB / cnt : 0;
            key = avgRB > -43 ? "7day_bootcamp" : "7day_beginner";
            log.info(`SpriteFix: classified 576x912 7-Day banner avgRB=${avgRB.toFixed(1)} -> ${key}`);
        }
    } else if (isSig) {
        const px = sample4x4(tex);
        if (px) {
            let bestDiff = 999;
            let bestKey: string | null = null;
            for (const sig of dcSigs) {
                if (sig.w !== w || sig.h !== h) continue;
                let dRawN = 0, dRawF = 0, dLinN = 0, dLinF = 0, dGamN = 0, dGamF = 0;
                for (let y = 0; y < 4; y++) {
                    for (let x = 0; x < 4; x++) {
                        const sIdx = (y * 4 + x) * 3;
                        const pN = (y * 4 + x) * 4;
                        const pF = ((3 - y) * 4 + x) * 4;
                        for (let c = 0; c < 3; c++) {
                            const sv = sig.rgb[sIdx + c];
                            const vn = px[pN + c], vf = px[pF + c];
                            const sLin = Math.pow(sv / 255, 2.2) * 255;
                            const sGam = Math.pow(sv / 255, 1 / 2.2) * 255;
                            dRawN += Math.abs(vn - sv);
                            dRawF += Math.abs(vf - sv);
                            dLinN += Math.abs(vn - sLin);
                            dLinF += Math.abs(vf - sLin);
                            dGamN += Math.abs(vn - sGam);
                            dGamF += Math.abs(vf - sGam);
                        }
                    }
                }
                const d = Math.min(dRawN, dRawF, dLinN, dLinF, dGamN, dGamF) / 48;
                if (d < bestDiff) { bestDiff = d; bestKey = sig.key; }
            }
            if (bestKey && bestDiff < 18) { // true matches score 6..16, other event banners 20..31
                key = bestKey;
                log.info(`SpriteFix: matched ${w}x${h} DirectCache -> ${key} (diff=${bestDiff.toFixed(1)})`);
            }
        }
    }
    dcMatchCache.set(id, key);
    return key;
}

// sprite/texture instance id -> RU key ("" = no replacement). Host-independent, stable answers only.
const spriteCache = new Map<number, string>();
const texCache = new Map<number, string>();
let hostDependent = false;

function texDims(tex: Il2Cpp.Object): string {
    return `${tex.method<number>("get_width").invoke()}x${tex.method<number>("get_height").invoke()}`;
}

function keyOfName(rawName: string | null): string | null {
    return resolveKey(rawName);
}

function spriteKey(orig: Il2Cpp.Object, host: Il2Cpp.Object | null): string | null {
    const sn = nameOf(orig);
    const k1 = keyOfName(sn);
    if (k1) return k1;
    try {
        const tex = orig.method<Il2Cpp.Object>("get_texture").invoke();
        if (tex && !tex.isNull()) {
            const tn = nameOf(tex);
            const k2 = keyOfName(tn);
            if (k2) return k2;
            // downloaded (unnamed) textures may still be a placeholder: don't remember a miss
            if (!sn && !tn) hostDependent = true;
            if (texDims(tex) === "576x912") hostDependent = true;
            return matchDirectCache(tex, host);
        }
    } catch { }
    return null;
}

function matchSprite(origP: NativePointer, hostP: NativePointer | null): Il2Cpp.Object | null {
    if (origP.isNull() || !alive(origP)) return null;
    const id = iid(origP);
    let key = spriteCache.get(id);
    if (key === undefined) {
        hostDependent = false;
        const host = hostP && !hostP.isNull() ? new Il2Cpp.Object(hostP).method<Il2Cpp.Object>("get_transform").invoke() : null;
        const k = spriteKey(new Il2Cpp.Object(origP), host);
        key = k ?? "";
        if (!hostDependent) {
            if (spriteCache.size > 50000) spriteCache.clear();
            spriteCache.set(id, key);
        }
    }
    return key ? getOrCreate(key)?.spr ?? null : null;
}

function matchTexture(origP: NativePointer, hostP: NativePointer | null): Il2Cpp.Object | null {
    if (origP.isNull() || !alive(origP)) return null;
    const id = iid(origP);
    let key = texCache.get(id);
    if (key === undefined) {
        const orig = new Il2Cpp.Object(origP);
        const tn = nameOf(orig);
        let k = keyOfName(tn);
        let dependent = false;
        if (!k) {
            try { dependent = !tn || texDims(orig) === "576x912"; } catch { }
            const host = hostP && !hostP.isNull() ? new Il2Cpp.Object(hostP).method<Il2Cpp.Object>("get_transform").invoke() : null;
            k = matchDirectCache(orig, host);
        }
        key = k ?? "";
        if (!dependent) {
            if (texCache.size > 50000) texCache.clear();
            texCache.set(id, key);
        }
    }
    return key ? getOrCreate(key)?.tex ?? null : null;
}

let imgCls: Il2Cpp.Class | null = null;
let rawImgCls: Il2Cpp.Class | null = null;
let findByType: Il2Cpp.Method<Il2Cpp.Array<Il2Cpp.Object>> | null = null;
let offSprite = -1;
let offTexture = -1;
let setSpriteFn: ((self: NativePointer, v: NativePointer) => void) | null = null;
let setTextureFn: ((self: NativePointer, v: NativePointer) => void) | null = null;
const pending: Il2Cpp.GCHandle[] = [];

/** Runs every frame from the main-thread ticker: applies sprites for Images enabled since last frame. */
export function flushPending(): void {
    if (pending.length === 0) return;
    const batch = pending.splice(0, pending.length);
    for (const h of batch) {
        try {
            const o = h.target;
            if (o && !o.isNull()) fixImage(o.handle);
        } catch { }
        try { h.free(); } catch { }
    }
}

function fixImage(img: NativePointer): void {
    if (offSprite < 0 || !setSpriteFn || !alive(img)) return;
    const spr = img.add(offSprite).readPointer();
    if (spr.isNull()) return;
    const rep = matchSprite(spr, img);
    if (rep && !rep.handle.equals(spr)) setSpriteFn(img, rep.handle);
}

function fixRaw(raw: NativePointer): void {
    if (offTexture < 0 || !setTextureFn || !alive(raw)) return;
    const tex = raw.add(offTexture).readPointer();
    if (tex.isNull()) return;
    const rep = matchTexture(tex, raw);
    if (rep && !rep.handle.equals(tex)) setTextureFn(raw, rep.handle);
}

export function install(): void {
    if (!ctx.settings.SpriteFix) return;
    ensureArchive();
    if (rawPngs.size === 0) return;

    imgCls = tryCls("UnityEngine.UI", "UnityEngine.UI.Image");
    rawImgCls = tryCls("UnityEngine.UI", "UnityEngine.UI.RawImage");
    const objCls = cls("UnityEngine.CoreModule", "UnityEngine.Object");
    findByType = findMethod(objCls, "FindObjectsByType", ["System.Type", "UnityEngine.FindObjectsSortMode"]);

    if (imgCls) {
        offSprite = fieldOffset(imgCls, "m_Sprite");
        const setSprite = imgCls.method("set_sprite", 1);
        setSpriteFn = nativeMethod(setSprite, "void", ["pointer"]);
        Interceptor.attach(setSprite.virtualAddress, {
            onEnter(args) {
                try {
                    const rep = matchSprite(args[1], args[0]);
                    if (rep) args[1] = rep.handle;
                } catch { }
            },
        });
        // Prefab-baked sprites never go through set_sprite: note Images as they get enabled and fix them
        // on the next tick. NOT inside OnEnable itself: changing a sprite there can happen during a canvas
        // rebuild, and Unity then silently skips the graphic (menus drawn half-empty).
        const isImage = classChecker(imgCls);
        const onEnable = imgCls.tryMethod("OnEnable", 0);
        if (onEnable && offSprite >= 0) {
            Interceptor.attach(onEnable.virtualAddress, {
                onEnter(args) {
                    try {
                        const p = args[0];
                        if (!p.isNull() && isImage(p) && pending.length < 4096)
                            pending.push(new Il2Cpp.Object(p).ref(false));
                    } catch { }
                },
            });
        }
    }
    if (rawImgCls) {
        offTexture = fieldOffset(rawImgCls, "m_Texture");
        const setTex = rawImgCls.method("set_texture", 1);
        setTextureFn = nativeMethod(setTex, "void", ["pointer"]);
        Interceptor.attach(setTex.virtualAddress, {
            onEnter(args) {
                try {
                    const rep = matchTexture(args[1], args[0]);
                    if (rep) args[1] = rep.handle;
                } catch { }
            },
        });
    }
    log.info(`SpriteFix hooks installed (m_Sprite@${offSprite}, m_Texture@${offTexture}).`);
}

/** Safety-net scan (throttled in index.ts). Per image: 2 memory reads + 1 map lookup. */
export function tick(): void {
    if (!ctx.settings.SpriteFix || rawPngs.size === 0 || !findByType) return;
    try {
        if (imgCls && offSprite >= 0) {
            const arr = findByType.invoke(imgCls.type.object, 0 as any).handle;
            const n = arrLen(arr);
            for (let i = 0; i < n; i++) {
                const p = arrAt(arr, i);
                if (!p.isNull()) fixImage(p);
            }
        }
        if (rawImgCls && offTexture >= 0) {
            const arr = findByType.invoke(rawImgCls.type.object, 0 as any).handle;
            const n = arrLen(arr);
            for (let i = 0; i < n; i++) {
                const p = arrAt(arr, i);
                if (!p.isNull()) fixRaw(p);
            }
        }
    } catch (e) {
        log.errorOf("SpriteFix.tick", e);
    }
}
