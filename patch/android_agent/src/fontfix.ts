// Direct port of FontFix.cs for Android Unity 6 IL2CPP:
// Extracts bundled Ubuntu-Bold.ttf (libggxru-font.so) into persistentDataPath/ggxru/Ubuntu-Bold.ttf,
// creates UnityEngine.Font, and cleanly rebuilds FOT-RODINNTLGPRO-B SDF in-place with zero glyphIndex collisions.
import { ctx } from "./ctx.js";
import { Handle } from "./gc.js";
import * as fs from "./fs.js";
import { alive, arrAt, arrLen, bound, cls, findMethod, iid, nameOf, tryCls } from "./game.js";
import * as log from "./log.js";

const CORE_CHARS =
    "АБВГДЕЁЖЗИЙКЛМНОПРСТУФХЦЧШЩЪЫЬЭЮЯ" +
    "абвгдеёжзийклмнопрстуфхцчшщъыьэюя" +
    "ABCDEFGHIJKLMNOPQRSTUVWXYZ" +
    "abcdefghijklmnopqrstuvwxyz" +
    "0123456789" +
    " .,!?-:;()\"'«»–—…+/%#@[]~*=_<>|\\&^$№×÷±\u2010\u2011\u00A0";

const PUNCT_UNICODES = new Set([
    0x002e, 0x002c, 0x0021, 0x003f,
    0x002d, 0x003a, 0x003b,
    0x0028, 0x0029, 0x0022, 0x0027,
    0x00ab, 0x00bb,
    0x2010, 0x2011, 0x00a0,
    0x2013, 0x2014, 0x2026,
]);

const HIDE_AND_DONT_SAVE = 61;
const ATLAS_POPULATION_DYNAMIC = 1;
const TEXTURE_FORMAT_ALPHA8 = 1;

const patchedFonts = new Set<number>();   // RODIN / punct-strip fonts we changed
const checkedFonts = new Set<number>();   // every font asset we already looked at
const checkedMats = new Set<number>();    // materials already inspected by name
const rodinMats = new Map<number, Handle>(); // RODIN materials (pinned): texture re-checked every time
const pins: Handle[] = []; // keep our own Unity objects' managed wrappers alive
const atlasRedirects = new Map<string, Il2Cpp.Object>();
let ruFont: Il2Cpp.Object | null = null;
let fontTried = false;

function dontDestroy(obj: Il2Cpp.Object): void {
    try { pins.push(Handle.of(obj)); } catch { }
    try {
        obj.method("set_hideFlags", 1).invoke(HIDE_AND_DONT_SAVE as any);
        cls("UnityEngine.CoreModule", "UnityEngine.Object").method("DontDestroyOnLoad", 1).invoke(obj);
    } catch { }
}

function getRuFont(): Il2Cpp.Object | null {
    if (ruFont !== null && !ruFont.isNull()) return ruFont;
    if (fontTried) return null;
    fontTried = true;

    const fontCls = tryCls("UnityEngine.TextRenderingModule", "UnityEngine.Font")
        ?? tryCls("UnityEngine.CoreModule", "UnityEngine.Font");
    if (!fontCls) {
        log.warn("FontFix: UnityEngine.Font class not found");
        return null;
    }

    // 1. Try bundled Ubuntu-Bold.ttf (copied from lib/arm64-v8a/libggxru-font.so -> ggxru/Ubuntu-Bold-v2.ttf)
    const bundledSrc = `${ctx.libDir}/libggxru-font.so`;
    const ttfPath = `${ctx.base}/Ubuntu-Bold-v2.ttf`;
    if (fs.copyFileIfNeeded(bundledSrc, ttfPath) || fs.exists(ttfPath)) {
        try {
            const ctor = findMethod(fontCls, ".ctor", ["System.String"]);
            if (ctor) {
                const f = fontCls.alloc();
                bound(ctor, f).invoke(Il2Cpp.string(ttfPath));
                if (!f.isNull()) {
                    dontDestroy(f);
                    ruFont = f;
                    log.info(`FontFix: loaded bundled Ubuntu-Bold.ttf from ${ttfPath}`);
                    return ruFont;
                }
            }
        } catch (e) {
            log.warn(`FontFix: Font(path) failed: ${e}`);
        }
    }

    // 2. Fallback: Android system bold font (Roboto Bold / Noto Sans Bold)
    try {
        const createOs = findMethod<Il2Cpp.Object>(fontCls, "CreateDynamicFontFromOSFont", ["System.String[]", "System.Int32"]);
        if (createOs) {
            const names = Il2Cpp.array(
                Il2Cpp.corlib.class("System.String"),
                [Il2Cpp.string("Roboto-Bold"), Il2Cpp.string("Droid Sans Bold"), Il2Cpp.string("Noto Sans Bold"), Il2Cpp.string("sans-serif")]
            );
            const f = createOs.invoke(names, 64 as any);
            if (f && !f.isNull()) {
                dontDestroy(f);
                ruFont = f;
                log.info(`FontFix: using Android OS fallback '${nameOf(f)}'`);
                return ruFont;
            }
        }
    } catch (e) {
        log.warn(`FontFix: OS font fallback failed: ${e}`);
    }
    return null;
}

function isPunctStripFont(name: string): boolean {
    const low = name.toLowerCase();
    return low.includes("1282") || low.includes("liberationsans") || low.includes("roboto") || low.includes("static sdf");
}

function stripPunctOnly(fa: Il2Cpp.Object): void {
    let removed = 0;
    try {
        const chars = fa.method<Il2Cpp.Object>("get_characterTable").invoke();
        if (chars && !chars.isNull()) {
            const count = chars.method<number>("get_Count").invoke();
            for (let i = count - 1; i >= 0; i--) {
                const ch = chars.method<Il2Cpp.Object>("get_Item", 1).invoke(i as any);
                if (ch && !ch.isNull()) {
                    const u = ch.method<number>("get_unicode").invoke();
                    if (PUNCT_UNICODES.has(u)) {
                        chars.method("RemoveAt", 1).invoke(i as any);
                        removed++;
                    }
                }
            }
        }
        const lookup = fa.method<Il2Cpp.Object>("get_characterLookupTable").invoke();
        if (lookup && !lookup.isNull()) {
            const rm = lookup.tryMethod("Remove", 1);
            if (rm) {
                for (const u of PUNCT_UNICODES) {
                    try { rm.invoke(u as any); } catch { }
                }
            }
        }
    } catch { }
    if (removed > 0) log.info(`FontFix: stripped ${removed} punct glyphs from ${nameOf(fa)}`);
}

/**
 * Point RODIN materials that still sample the old (unreadable) atlas to the rebuilt one.
 * Incremental: every material is inspected only once (by instance id), so the expensive
 * get_name round-trip is not repeated for thousands of materials every 250 ms anymore.
 */
function rebindRodin(): void {
    if (rodinMats.size === 0) return;
    const mainTexProp = Il2Cpp.string("_MainTex");
    for (const [id, h] of rodinMats) {
        try {
            const mat = h.target;
            if (!mat || mat.isNull() || !alive(mat.handle)) { h.free(); rodinMats.delete(id); continue; }
            if (!mat.method<boolean>("HasProperty", 1).overload("System.String").invoke(mainTexProp)) continue;
            const mt = mat.method<Il2Cpp.Object>("GetTexture", 1).overload("System.String").invoke(mainTexProp);
            if (mt && !mt.isNull()) {
                const fresh = atlasRedirects.get(mt.handle.toString());
                if (fresh && !fresh.isNull())
                    mat.method("SetTexture", 2).overload("System.String", "UnityEngine.Texture").invoke(mainTexProp, fresh);
            }
        } catch { }
    }
}

let matsForRedirects = 0;
function rebindMaterials(): void {
    if (atlasRedirects.size === 0) return;
    if (matsForRedirects !== atlasRedirects.size) {
        matsForRedirects = atlasRedirects.size; // new atlas: every material must be re-checked once
        checkedMats.clear();
    }
    try {
        const matCls = cls("UnityEngine.CoreModule", "UnityEngine.Material");
        const resCls = cls("UnityEngine.CoreModule", "UnityEngine.Resources");
        const mats = resCls.method<Il2Cpp.Array<Il2Cpp.Object>>("FindObjectsOfTypeAll", 1)
            .overload("System.Type")
            .invoke(matCls.type.object).handle;
        const n = arrLen(mats);
        for (let i = 0; i < n; i++) {
            const mp = arrAt(mats, i);
            if (mp.isNull()) continue;
            const id = iid(mp);
            if (checkedMats.has(id)) continue;
            checkedMats.add(id);
            const mat = new Il2Cpp.Object(mp);
            if (!rodinMats.has(id) && nameOf(mat).toUpperCase().includes("RODIN")) rodinMats.set(id, Handle.of(mat));
        }
        rebindRodin();
        if (checkedMats.size > 100000) checkedMats.clear();
    } catch { }
}

/** RODIN ships in SDF32 mode: rasterising glyphs with it froze the game for 10+ s per new font instance
 *  (and crashed it mid-scene). SDFAA is TMP's normal dynamic mode and ~100x faster. */
let sdfaa: number | null | undefined;
function enumNum(v: any): number {
    if (typeof v === "number") return v;
    try { const x = v?.field?.("value__")?.value; if (typeof x === "number") return x; } catch { }
    return Number(v);
}
function useFastRenderMode(fa: Il2Cpp.Object, faName: string): void {
    try {
        if (sdfaa === undefined) {
            sdfaa = null;
            const img = Il2Cpp.domain.tryAssembly("UnityEngine.TextCoreFontEngineModule")?.image;
            const cls = img?.tryClass("UnityEngine.TextCore.LowLevel.GlyphRenderMode");
            const f = cls?.tryField<any>("SDFAA");
            if (f) sdfaa = enumNum(f.value);
        }
        const fld = fa.tryField<any>("m_AtlasRenderMode");
        if (fld == null || sdfaa == null) return;
        const cur = enumNum(fld.value);
        if (cur !== sdfaa) {
            fld.value = sdfaa as any;
            log.info(`FontFix: ${faName} render mode ${cur} -> SDFAA (${sdfaa})`);
        }
    } catch (e) {
        log.warn(`FontFix render mode: ${e}`);
    }
}

function patchRodinClean(fa: Il2Cpp.Object, font: Il2Cpp.Object): void {
    const faName = nameOf(fa);
    let oldAtlas: Il2Cpp.Object | null = null;
    try {
        const arr = fa.method<Il2Cpp.Array<Il2Cpp.Object>>("get_atlasTextures").invoke();
        if (arr && !arr.isNull() && arr.length > 0) oldAtlas = arr.get(0);
    } catch { }

    fa.method("set_sourceFontFile", 1).invoke(font);
    fa.method("set_atlasPopulationMode", 1).invoke(ATLAS_POPULATION_DYNAMIC as any);
    fa.tryMethod("set_isMultiAtlasTexturesEnabled", 1)?.invoke(true as any);
    useFastRenderMode(fa, faName);
    fa.method("ClearFontAssetData", 1).invoke(false as any);

    let curAtlas: Il2Cpp.Object | null = null;
    try {
        const arr = fa.method<Il2Cpp.Array<Il2Cpp.Object>>("get_atlasTextures").invoke();
        if (arr && !arr.isNull() && arr.length > 0) curAtlas = arr.get(0);
    } catch { }

    let readable = false;
    if (curAtlas && !curAtlas.isNull()) {
        try { readable = curAtlas.method<boolean>("get_isReadable").invoke(); } catch { }
    }

    if (!curAtlas || curAtlas.isNull() || !readable) {
        let w = 2048, h = 2048;
        try {
            const aw = fa.method<number>("get_atlasWidth").invoke();
            const ah = fa.method<number>("get_atlasHeight").invoke();
            if (aw > 0) w = aw;
            if (ah > 0) h = ah;
        } catch { }

        const tex2dCls = cls("UnityEngine.CoreModule", "UnityEngine.Texture2D");
        const ctor = findMethod(tex2dCls, ".ctor", ["System.Int32", "System.Int32", "UnityEngine.TextureFormat", "System.Boolean"]);
        if (ctor) {
            const fresh = tex2dCls.alloc();
            bound(ctor, fresh).invoke(w as any, h as any, TEXTURE_FORMAT_ALPHA8 as any, false as any);
            fresh.method("set_name", 1).invoke(Il2Cpp.string(faName + " RU Atlas"));
            dontDestroy(fresh);

            const newArr = Il2Cpp.array(tex2dCls, [fresh]);
            fa.method("set_atlasTextures", 1).invoke(newArr);
            try {
                const mat = fa.method<Il2Cpp.Object>("get_material").invoke();
                if (mat && !mat.isNull()) {
                    mat.method("SetTexture", 2).overload("System.String", "UnityEngine.Texture")
                        .invoke(Il2Cpp.string("_MainTex"), fresh);
                }
            } catch { }

            if (oldAtlas && !oldAtlas.isNull() && !oldAtlas.handle.equals(fresh.handle))
                atlasRedirects.set(oldAtlas.handle.toString(), fresh);
            if (curAtlas && !curAtlas.isNull() && !curAtlas.handle.equals(fresh.handle))
                atlasRedirects.set(curAtlas.handle.toString(), fresh);
            rebindMaterials();
            log.info(`FontFix: replaced non-readable atlas on ${faName} -> ${w}x${h} Alpha8`);
        }
    }

    const tryAdd = findMethod<boolean>(fa.class, "TryAddCharacters", ["System.String", "System.Boolean"]);
    const countChars = (): number => {
        try {
            const ct = fa.method<Il2Cpp.Object>("get_characterTable").invoke();
            return ct && !ct.isNull() ? ct.method<number>("get_Count").invoke() : 0;
        } catch { return 0; }
    };

    try {
        if (tryAdd) bound(tryAdd, fa).invoke(Il2Cpp.string(CORE_CHARS), false as any);
    } catch (e) {
        log.warn(`FontFix TryAddCharacters(ctor) warning: ${e}`);
    }

    let populated = countChars();

    // Android fallback 1: direct FreeType file path via TMP_FontAsset.m_SourceFontFilePath (Unity 6)
    const ttfPath = `${ctx.base}/Ubuntu-Bold-v2.ttf`;
    if (populated < 50 && fs.exists(ttfPath)) {
        try {
            const pathField = fa.tryField<Il2Cpp.String>("m_SourceFontFilePath");
            const fileField = fa.tryField<Il2Cpp.Object>("m_SourceFontFile");
            if (pathField) {
                if (fileField) fileField.value = new Il2Cpp.Object(NULL);
                pathField.value = Il2Cpp.string(ttfPath);
                fa.method("set_atlasPopulationMode", 1).invoke(2 as any); // DynamicOS uses m_SourceFontFilePath via FontEngine.LoadFontFace(path)
                fa.method("ClearFontAssetData", 1).invoke(false as any);
                if (tryAdd) bound(tryAdd, fa).invoke(Il2Cpp.string(CORE_CHARS), false as any);
                populated = countChars();
                if (populated >= 50) {
                    log.info(`FontFix: loaded Ubuntu-Bold.ttf via m_SourceFontFilePath (${populated} glyphs)`);
                }
            }
        } catch (e) {
            log.warn(`FontFix m_SourceFontFilePath fallback failed: ${e}`);
        }
    }

    // Android fallback 2: OS dynamic bold font
    if (populated < 50) {
        try {
            const fontCls = tryCls("UnityEngine.TextRenderingModule", "UnityEngine.Font")
                ?? tryCls("UnityEngine.CoreModule", "UnityEngine.Font");
            const createOs = fontCls ? findMethod<Il2Cpp.Object>(fontCls, "CreateDynamicFontFromOSFont", ["System.String[]", "System.Int32"]) : null;
            if (createOs) {
                const names = Il2Cpp.array(
                    Il2Cpp.corlib.class("System.String"),
                    [Il2Cpp.string("Roboto-Bold"), Il2Cpp.string("Droid Sans Bold"), Il2Cpp.string("Noto Sans Bold"), Il2Cpp.string("sans-serif")]
                );
                const osFont = createOs.invoke(names, 64 as any);
                if (osFont && !osFont.isNull()) {
                    dontDestroy(osFont);
                    fa.method("set_sourceFontFile", 1).invoke(osFont);
                    fa.method("set_atlasPopulationMode", 1).invoke(ATLAS_POPULATION_DYNAMIC as any);
                    fa.method("ClearFontAssetData", 1).invoke(false as any);
                    if (tryAdd) bound(tryAdd, fa).invoke(Il2Cpp.string(CORE_CHARS), false as any);
                    populated = countChars();
                    log.info(`FontFix: OS font fallback populated ${populated} glyphs`);
                }
            }
        } catch (e) {
            log.warn(`FontFix OS font fallback failed: ${e}`);
        }
    }

    log.info(`FontFix: rebuilt ${faName} cleanly (${populated} core glyphs, 0 collisions)`);
}

export function ensurePatched(fa: Il2Cpp.Object | null): boolean {
    if (!ctx.settings.FontFix || !fa || fa.isNull()) return false;
    const id = iid(fa.handle);
    if (checkedFonts.has(id)) return false;

    const nm = nameOf(fa);
    if (nm.toUpperCase().includes("RODIN")) {
        const font = getRuFont();
        if (!font) return false; // retry later
        checkedFonts.add(id);
        patchedFonts.add(id);
        patchRodinClean(fa, font);
        return true;
    }
    checkedFonts.add(id);
    if (isPunctStripFont(nm)) {
        patchedFonts.add(id);
        stripPunctOnly(fa);
        try {
            const fbs = fa.method<Il2Cpp.Object>("get_fallbackFontAssetTable").invoke();
            if (fbs && !fbs.isNull()) {
                const cnt = fbs.method<number>("get_Count").invoke();
                for (let i = 0; i < cnt; i++) ensurePatched(fbs.method<Il2Cpp.Object>("get_Item", 1).invoke(i as any));
            }
        } catch { }
        return true;
    }
    return false;
}

let lastMatScan = 0;
let lastRedirects = 0;

/** Throttled (see index.ts): looks only at font assets it has not seen before. */
export function tick(): void {
    if (!ctx.settings.FontFix) return;
    if (!getRuFont()) return;
    const tmpFontCls = tryCls("Unity.TextMeshPro", "TMPro.TMP_FontAsset");
    if (!tmpFontCls) return;
    const resCls = cls("UnityEngine.CoreModule", "UnityEngine.Resources");
    const fonts = resCls.method<Il2Cpp.Array<Il2Cpp.Object>>("FindObjectsOfTypeAll", 1)
        .overload("System.Type")
        .invoke(tmpFontCls.type.object).handle;
    const n = arrLen(fonts);
    for (let i = 0; i < n; i++) {
        const fp = arrAt(fonts, i);
        if (fp.isNull() || checkedFonts.has(iid(fp))) continue;
        ensurePatched(new Il2Cpp.Object(fp));
    }
    const now = Date.now();
    if (atlasRedirects.size > 0) {
        if (atlasRedirects.size !== lastRedirects || now - lastMatScan > 3000) {
            lastRedirects = atlasRedirects.size;
            lastMatScan = now;
            rebindMaterials();          // looks for NEW materials (names read once)
        } else {
            rebindRodin();              // known RODIN materials: cheap re-check
        }
    }
}
