// UI text (TMP) translation — optimized port of UiText.cs + TextFit.cs for Android Unity 6 IL2CPP.
//
// Performance notes (this file was the main source of lag on phones):
//  * set_text / SetText are hooked with a plain Interceptor.attach that rewrites args[1]; no bridge
//    `.implementation`, no re-invoking the original through reflection.
//  * The text translation is a pure function of the string and is memoized (textCache).
//  * Everything that depends on the label (name, parents, Button, private/chat, mission row …) is
//    computed ONCE per label instance id and cached (labelInfo), instead of walking 12 parents with
//    get_name on every single set_text call.
//  * Strings without any letters (timers, counters, numbers) are rejected before any lookup.
//  * Font patch check reads TMP_Text.m_fontAsset directly from memory.
import { ctx } from "./ctx.js";
import * as fontfix from "./fontfix.js";
import {
    arrAt, arrLen, bound, classChecker, cls, componentMethod, fieldOffset, findMethod, hasComponent,
    hasComponentInParent, iid, nameOf, nativeMethod, readStr, tryCls,
} from "./game.js";
import * as log from "./log.js";
import { hasCyrillic, hasLetters, normalize, reflowUiProseAndProtect, type RuStore } from "./store.js";
import { captureUserName, resolveUserNameText } from "./story.js";

const EDGES = /^((?:<[^>]+>|\s)*)(.*?)((?:<[^>]+>|\s)*)$/s;
const NO_WRAP = 0;
const NORMAL_WRAP = 1;
const OVERFLOW_OVERFLOW = 0;
const HORIZONTAL_LEFT = 1;    // TMPro.HorizontalAlignmentOptions.Left
const VERTICAL_BOTTOM = 1024; // TMPro.VerticalAlignmentOptions.Bottom
const MAX_CACHE = 30000;
const MULTIPLIER_RE = /^[xX×]\s?\d+$/;

// ---------------------------------------------------------------- text cache (pure)

interface TextResult {
    out: string;        // final text (raw if untouched)
    translated: boolean;
    fromUi: boolean;
}
const UNTOUCHED: TextResult = { out: "", translated: false, fromUi: false };
const textCache = new Map<string, TextResult>();
let cacheRevision = -1;

function lookup(store: RuStore, key: string): { val: string; fromUi: boolean } | null {
    const u = store.ui.get(key);
    if (u !== undefined) return { val: u, fromUi: true };
    const m = store.master.get(key);
    if (m !== undefined) return { val: m, fromUi: false };
    const n = store.names.get(key);
    if (n !== undefined) return { val: n, fromUi: false };
    return null;
}

function computeText(raw: string): TextResult {
    const store = ctx.store;
    const norm = normalize(raw);

    let fromUi = false;
    let ru: string | null = null;
    const h1 = lookup(store, raw) ?? (norm !== raw ? lookup(store, norm) : null);
    if (h1) { ru = h1.val; fromUi = h1.fromUi; }

    if (ru === null) {
        const f = store.translateUiFormat(norm);
        if (f !== null) { ru = f; fromUi = true; }
    }

    if (ru === null && (raw.indexOf("<") >= 0 || /^\s|\s$/.test(raw))) {
        const m = EDGES.exec(norm);
        if (m && m[2].length > 0 && (m[1].length > 0 || m[3].length > 0)) {
            const h2 = lookup(store, m[2]);
            if (h2) { ru = m[1] + h2.val + m[3]; fromUi = h2.fromUi; }
        }
    }

    if (ru === null && raw.indexOf("\n") >= 0) {
        const parts = norm.split("\n");
        let anyChanged = false;
        for (let i = 0; i < parts.length; i++) {
            const line = parts[i];
            if (!line.trim()) continue;
            let lineRu: string | null = null;
            let lineUi = false;
            const lh = lookup(store, line);
            if (lh) { lineRu = lh.val; lineUi = lh.fromUi; }
            else {
                const lf = store.translateUiFormat(line);
                if (lf !== null) { lineRu = lf; lineUi = true; }
            }
            if (lineRu === null && (line.indexOf("<") >= 0 || /^\s|\s$/.test(line))) {
                const m = EDGES.exec(line);
                if (m && m[2].length > 0 && (m[1].length > 0 || m[3].length > 0)) {
                    const ih = lookup(store, m[2]);
                    if (ih) { lineRu = m[1] + ih.val + m[3]; lineUi = ih.fromUi; }
                    else {
                        const ifmt = store.translateUiFormat(m[2]);
                        if (ifmt !== null) { lineRu = m[1] + ifmt + m[3]; lineUi = true; }
                    }
                }
            }
            if (lineRu !== null && lineRu !== line) {
                parts[i] = lineRu;
                anyChanged = true;
                if (lineUi) fromUi = true;
            }
        }
        if (anyChanged) ru = parts.join("\n");
    }

    if (ru !== null && ru !== raw) return { out: reflowUiProseAndProtect(ru), translated: true, fromUi };
    if (hasCyrillic(raw)) {
        const re = reflowUiProseAndProtect(raw);
        return re === raw ? UNTOUCHED : { out: re, translated: false, fromUi: false };
    }
    return UNTOUCHED;
}

function textFor(raw: string): TextResult {
    if (cacheRevision !== ctx.store.revision) {
        cacheRevision = ctx.store.revision;
        textCache.clear();
    }
    let r = textCache.get(raw);
    if (r === undefined) {
        r = computeText(raw);
        if (textCache.size >= MAX_CACHE) textCache.clear();
        textCache.set(raw, r);
    }
    return r;
}

// ---------------------------------------------------------------- per-label info (cached)

interface LabelInfo {
    name: string;
    userName: boolean;     // UserNameText / UserName / PlayerName
    priv: boolean;         // chat, input fields, player-chosen names
    header: boolean;       // scenario speaker/team header
    inButton: boolean;
    missionCtx: boolean;   // under a "Mission" node and not inside a popup/dialog first
    hasMarquee: boolean;   // has the game's TextMarquee (scrolls long lines itself)
    fitted: boolean;
    lastKey: string | null;  // text we last styled for
    lastOut: string;         // what style() returned for it
}
const labels = new Map<number, LabelInfo>();

let buttonCls: Il2Cpp.Class | null = null;
let marqueeCls: Il2Cpp.Class | null = null;
let screens: Il2Cpp.Class[] = [];
let badgeCls: Il2Cpp.Class | null = null;
let uguiCls: Il2Cpp.Class;
let getLabels: Il2Cpp.Method<Il2Cpp.Array<Il2Cpp.Object>> | null = null;
let findByType: Il2Cpp.Method<Il2Cpp.Array<Il2Cpp.Object>> | null = null;
let offText = -1;
let offFont = -1;
let setTextFn: ((self: NativePointer, v: NativePointer) => void) | null = null;
const checkedFonts = new Set<string>();

function labelInfo(p: NativePointer): LabelInfo {
    const id = iid(p);
    let info = labels.get(id);
    if (info) return info;
    const label = new Il2Cpp.Object(p);
    const n = nameOf(label);
    info = {
        name: n,
        userName: n === "UserNameText" || n === "UserName" || n === "PlayerName",
        priv: false,
        header: false,
        inButton: false,
        missionCtx: false,
        hasMarquee: false,
        fitted: false,
        lastKey: null,
        lastOut: "",
    };
    try {
        const nlow = n.toLowerCase();
        const isPlaceholder = nlow.includes("placeholder");
        if (!isPlaceholder && (n === "UserNameText" || n === "UserName" || n === "FriendName" || n === "PlayerName" || n === "CircleName" || n === "TextViewText"))
            info.priv = true;
        const headerName = nlow.includes("speaker") || nlow.includes("team") || nlow.includes("group") || nlow === "nametext" || nlow === "name";
        let missionDecided = false;
        let t = label.method<Il2Cpp.Object>("get_transform").invoke();
        for (let d = 0; d < 12 && t && !t.isNull(); d++) {
            const tn = nameOf(t);
            const tl = tn.toLowerCase();
            if (!isPlaceholder && (tn.includes("InputField") || tn.includes("Chat"))) info.priv = true;
            if (headerName && (tl.includes("scenario") || tl.includes("adv"))) info.header = true;
            if (!missionDecided) {
                if (tl.includes("popup") || tl.includes("dialog")) missionDecided = true;
                else if (tl.includes("mission")) { info.missionCtx = true; missionDecided = true; }
            }
            t = t.method<Il2Cpp.Object>("get_parent").invoke();
        }
        info.inButton = buttonCls !== null && hasComponentInParent(label, buttonCls);
        if (marqueeCls) {
            const mq = bound(componentMethod("GetComponent", "System.Type"), label).invoke(marqueeCls.type.object) as Il2Cpp.Object;
            if (mq && !mq.isNull()) {
                info.hasMarquee = true;
                try {
                    if (!mq.method<boolean>("get_enabled").invoke()) mq.method("set_enabled", 1).invoke(true as any);
                } catch { }
            }
        }
        if (info.header && label.method<number>("get_verticalAlignment").invoke() !== VERTICAL_BOTTOM)
            label.method("set_verticalAlignment", 1).invoke(VERTICAL_BOTTOM as any);
    } catch { }
    if (labels.size >= 20000) labels.clear();
    labels.set(id, info);
    return info;
}

function ensureFont(p: NativePointer): void {
    if (offFont < 0 || !ctx.settings.FontFix) return;
    const fa = p.add(offFont).readPointer();
    if (fa.isNull()) return;
    const key = fa.toString();
    if (checkedFonts.has(key)) return;
    checkedFonts.add(key);
    try {
        if (fontfix.ensurePatched(new Il2Cpp.Object(fa))) {
            try { new Il2Cpp.Object(p).method("ForceMeshUpdate", 2).invoke(true as any, true as any); } catch { }
        }
    } catch { }
}

function getRectRatio(label: Il2Cpp.Object): number {
    try {
        const rt = label.method<Il2Cpp.Object>("get_rectTransform").invoke();
        if (!rt || rt.isNull()) return 0;
        const rect = rt.method<Il2Cpp.ValueType>("get_rect").invoke();
        const w = rect.method<number>("get_width").invoke();
        const h = rect.method<number>("get_height").invoke();
        return h > 0 ? w / h : 0;
    } catch {
        return 0;
    }
}

function rectHeight(label: Il2Cpp.Object): number {
    try {
        const rt = label.method<Il2Cpp.Object>("get_rectTransform").invoke();
        if (!rt || rt.isNull()) return 0;
        return rt.method<Il2Cpp.ValueType>("get_rect").invoke().method<number>("get_height").invoke();
    } catch {
        return 0;
    }
}

function isMissionRow(info: LabelInfo, label: Il2Cpp.Object, text: string): boolean {
    if (!info.missionCtx || info.inButton || !text || text.length <= 20) return false;
    return rectHeight(label) <= 88;
}

function isCompactButton(info: LabelInfo, ru: string, fromUi: boolean): boolean {
    if (!ru || ru.length > 32) return false;
    if (fromUi && ru.indexOf("\n") >= 0) return true;
    return info.inButton;
}

function fitMissionRow(label: Il2Cpp.Object): void {
    try {
        if (marqueeCls) {
            const mq = bound(componentMethod("GetComponent", "System.Type"), label).invoke(marqueeCls.type.object) as Il2Cpp.Object;
            if (mq && !mq.isNull()) {
                // the game's marquee scrolls long lines: keep it on and keep the font size
                if (!mq.method<boolean>("get_enabled").invoke()) mq.method("set_enabled", 1).invoke(true as any);
                return;
            }
        }
    } catch { }
    try {
        label.method("set_textWrappingMode", 1).invoke(NO_WRAP as any);
        label.method("set_horizontalAlignment", 1).invoke(HORIZONTAL_LEFT as any);
        const auto = label.method<boolean>("get_enableAutoSizing").invoke();
        const maxSz = auto ? label.method<number>("get_fontSizeMax").invoke() : label.method<number>("get_fontSize").invoke();
        if (maxSz > 10) {
            label.method("set_fontSizeMax", 1).invoke(Math.min(maxSz, 26) as any);
            label.method("set_fontSizeMin", 1).invoke(10 as any);
            label.method("set_enableAutoSizing", 1).invoke(true as any);
        }
    } catch { }
}

function isSmartDevice(s: string): boolean {
    return s === "Смарт-девайс" || s === "Смарт‑девайс";
}

function fitOnce(info: LabelInfo, label: Il2Cpp.Object, orig: string, ru: string, fromUi: boolean): void {
    if (info.fitted || !ctx.settings.FitUiLabels) return;
    info.fitted = true;
    try {
        if (isMissionRow(info, label, ru)) { fitMissionRow(label); return; }
        if (isCompactButton(info, ru, fromUi)) label.method("set_lineSpacing", 1).invoke(-72 as any);
        else if (label.method<number>("get_lineSpacing").invoke() < 0) label.method("set_lineSpacing", 1).invoke(0 as any);

        if (fromUi && orig.indexOf("\n") < 0 && ru.indexOf("\n") < 0) {
            const ratio = getRectRatio(label);
            if (isSmartDevice(ru) || (ratio >= 1.45 && ru.length <= 18))
                label.method("set_textWrappingMode", 1).invoke(NO_WRAP as any);
        } else if (ru.length > 42) {
            label.method("set_textWrappingMode", 1).invoke(NORMAL_WRAP as any);
        }

        if (label.method<boolean>("get_enableAutoSizing").invoke()) return;
        const sz = label.method<number>("get_fontSize").invoke();
        if (sz <= 10) return;
        label.method("set_fontSizeMax", 1).invoke(sz as any);
        label.method("set_fontSizeMin", 1).invoke(Math.max(8, sz * 0.55) as any);
        label.method("set_enableAutoSizing", 1).invoke(true as any);
    } catch { }
}

/** Label-dependent layout tweaks. Runs only when the label shows a new text. Returns final text. */
function style(info: LabelInfo, p: NativePointer, raw: string, r: TextResult, out: string): string {
    if (info.lastKey === out) return info.lastOut;
    if (info.hasMarquee) { info.lastKey = out; info.lastOut = out; return out; }
    const key = out;
    out = styleInner(info, p, raw, r, out);
    info.lastKey = key;
    info.lastOut = out;
    return out;
}

function styleInner(info: LabelInfo, p: NativePointer, raw: string, r: TextResult, out: string): string {
    const label = new Il2Cpp.Object(p);
    if (!r.translated) {
        if (isMissionRow(info, label, out)) fitMissionRow(label);
        return out;
    }
    try {
        if (isSmartDevice(out)) {
            label.method("set_textWrappingMode", 1).invoke(NO_WRAP as any);
            label.method("set_overflowMode", 1).invoke(OVERFLOW_OVERFLOW as any);
            const auto = label.method<boolean>("get_enableAutoSizing").invoke();
            const maxSz = auto ? label.method<number>("get_fontSizeMax").invoke() : label.method<number>("get_fontSize").invoke();
            label.method("set_fontSizeMax", 1).invoke(maxSz as any);
            label.method("set_fontSizeMin", 1).invoke(8 as any);
            label.method("set_enableAutoSizing", 1).invoke(true as any);
        } else if (isMissionRow(info, label, out)) {
            fitMissionRow(label);
        } else if (isCompactButton(info, out, r.fromUi)) {
            if ((out === "Профиль\nученицы" || out === "Базовые\nхар-ки" || out === "Базовые\nхар‑ки") && getRectRatio(label) >= 3.2) {
                out = out.replace(/\n/g, " ");
                label.method("set_textWrappingMode", 1).invoke(NO_WRAP as any);
            } else {
                label.method("set_lineSpacing", 1).invoke(-72 as any);
            }
        }
    } catch { }
    fitOnce(info, label, raw, out, r.fromUi);
    return out;
}

/** Returns the replacement text, or null when the text must stay as is. */
export function translateFast(raw: string | null, p: NativePointer | null): string | null {
    if (p !== null) ensureFont(p);
    if (!raw) return null;
    // timers, counters, scores, punctuation-only: nothing to translate
    if (!hasLetters(raw) && raw.indexOf("%") < 0) return null;
    if (raw.length <= 5 && MULTIPLIER_RE.test(raw.trim())) return null; // x2 / x3 multipliers

    let info: LabelInfo | null = null;
    if (p !== null) {
        info = labelInfo(p);
        if (info.userName) captureUserName(raw);
        if (info.priv && raw !== "Stamp sent") return null;
        // TextMarquee rewrites the (already Russian) text doubled for looping: leave it untouched,
        // otherwise each rewrite looks like a new text and the marquee never scrolls
        if (info.hasMarquee && hasCyrillic(raw)) return null;
    }

    const r = textFor(raw);
    let out = r === UNTOUCHED ? raw : r.out;
    if (out.indexOf("%") >= 0 && out.toLowerCase().indexOf("%username") >= 0) out = resolveUserNameText(out);
    if (info !== null && p !== null && (r !== UNTOUCHED || info.missionCtx)) out = style(info, p, raw, r, out);
    return out === raw ? null : out;
}

// ---------------------------------------------------------------- hooks

function hookSetter(m: Il2Cpp.Method<any>, what: string): void {
    Interceptor.attach(m.virtualAddress, {
        onEnter(args) {
            try {
                const sp = args[1];
                if (sp.isNull()) return;
                const raw = readStr(sp);
                const ru = translateFast(raw, args[0]);
                if (ru !== null) args[1] = Il2Cpp.string(ru).handle;
            } catch (e) {
                log.errorOf(what, e);
            }
        },
    });
}

function applyToLabel(p: NativePointer): boolean {
    if (offText < 0 || !setTextFn) return false;
    const cur = readStr(p.add(offText).readPointer());
    const ru = translateFast(cur, p);
    if (ru === null) return false;
    setTextFn(p, Il2Cpp.string(ru).handle);
    return true;
}

export function install(): void {
    buttonCls = tryCls("UnityEngine.UI", "UnityEngine.UI.Button");
    marqueeCls = tryCls("Utilities", "Assets.Utilities.TextMarquee");
    screens = [
        tryCls("GameUi", "Assets.GameUi.Episode.EpisodeComponent"),
        tryCls("GameUi", "Assets.GameUi.Episode.MainChapter.MainChapterComponent"),
        tryCls("GameUi", "Assets.GameUi.Episode.EventChapter.EventChapterComponent"),
    ].filter((c): c is Il2Cpp.Class => c !== null);
    badgeCls = tryCls("GameUi", "Assets.GameUi.Trophy.TrophyComponent");

    uguiCls = cls("Unity.TextMeshPro", "TMPro.TextMeshProUGUI");
    const generic = cls("UnityEngine.CoreModule", "UnityEngine.Component").methods.find(
        m => m.name === "GetComponentsInChildren" && m.isGeneric && m.parameterCount === 1 && m.parameters[0].type.name === "System.Boolean"
    );
    if (generic) getLabels = generic.inflate<Il2Cpp.Array<Il2Cpp.Object>>(uguiCls);
    findByType = findMethod(cls("UnityEngine.CoreModule", "UnityEngine.Object"), "FindObjectsByType", ["System.Type", "UnityEngine.FindObjectsSortMode"]);
    try { componentMethod("GetComponent", "System.Type"); } catch { }

    const tmp = cls("Unity.TextMeshPro", "TMPro.TMP_Text");
    offText = fieldOffset(tmp, "m_text");
    offFont = fieldOffset(tmp, "m_fontAsset");
    const setText = tmp.method("set_text", 1);
    setTextFn = nativeMethod(setText, "void", ["pointer"]);
    log.info(`UI: m_text@${offText} m_fontAsset@${offFont}`);

    hookSetter(setText, "ui set_text");
    try {
        hookSetter(tmp.method("SetText", 1).overload("System.String"), "ui SetText");
    } catch (e) {
        log.warn(`UI: SetText(string) not hooked: ${e}`);
    }

    // TextMeshProUGUI.OnEnable: labels whose text comes straight from the prefab
    const onEnable = uguiCls.method("OnEnable");
    const isUgui = classChecker(uguiCls);
    Interceptor.attach(onEnable.virtualAddress, {
        onEnter(args) {
            (this as any).self = args[0];
        },
        onLeave() {
            try {
                const p = (this as any).self as NativePointer;
                if (p && !p.isNull() && isUgui(p)) applyToLabel(p);
            } catch (e) {
                log.errorOf("ui OnEnable", e);
            }
        },
    });
    log.info("UI hooks installed (fast path).");
}

export function sweepActive(): void {
    if (!findByType) return;
    try {
        const arr = findByType.invoke(uguiCls.type.object, 0 as any).handle;
        let hit = 0;
        const n = arrLen(arr);
        for (let i = 0; i < n; i++) {
            const lbl = arrAt(arr, i);
            if (!lbl.isNull() && applyToLabel(lbl)) hit++;
        }
        if (hit > 0) log.info(`UI sweepActive: translated ${hit} already-visible label(s).`);
    } catch (e) {
        log.errorOf("ui sweepActive", e);
    }
}

// ---------------------------------------------------------------- periodic auto-fit (throttled)

const textFitted = new Set<number>();
const screenSeen = new Map<number, number>();
const marqueeDone = new Set<number>();
const marqueeNext = new Map<number, number>();

function labelsIn(comp: NativePointer): NativePointer[] {
    const arr = bound(getLabels!, new Il2Cpp.Object(comp)).invoke(true as any).handle;
    const out: NativePointer[] = [];
    const n = arrLen(arr);
    for (let i = 0; i < n; i++) out.push(arrAt(arr, i));
    return out;
}

function forEachOfType(klass: Il2Cpp.Class, fn: (p: NativePointer) => void): void {
    const arr = findByType!.invoke(klass.type.object, 0 as any).handle;
    const n = arrLen(arr);
    for (let i = 0; i < n; i++) {
        const p = arrAt(arr, i);
        if (!p.isNull()) fn(p);
    }
}

export function tickTextFit(): void {
    if (!ctx.settings.FitUiLabels || !findByType || !getLabels) return;
    const now = Date.now();
    const due = (p: NativePointer): boolean => {
        const id = iid(p);
        const next = screenSeen.get(id) ?? 0;
        if (now < next) return false;
        screenSeen.set(id, now + 3000); // list cells are reused: re-scan a screen at most every 3 s
        return true;
    };

    for (const sc of screens) {
        forEachOfType(sc, scr => {
            if (!due(scr)) return;
            for (const lp of labelsIn(scr)) {
                const id = iid(lp);
                if (textFitted.has(id)) continue;
                textFitted.add(id);
                const l = new Il2Cpp.Object(lp);
                if (l.method<boolean>("get_enableAutoSizing").invoke()) continue;
                if (marqueeCls && hasComponent(l, marqueeCls)) continue;
                const sz = l.method<number>("get_fontSize").invoke();
                l.method("set_fontSizeMax", 1).invoke(sz as any);
                l.method("set_fontSizeMin", 1).invoke(Math.max(8, sz * 0.6) as any);
                l.method("set_enableAutoSizing", 1).invoke(true as any);
            }
        });
    }
    if (badgeCls) {
        forEachOfType(badgeCls, b => {
            if (!due(b)) return;
            for (const lp of labelsIn(b)) {
                const id = iid(lp);
                if (textFitted.has(id)) continue;
                textFitted.add(id);
                const l = new Il2Cpp.Object(lp);
                const sz = l.method<boolean>("get_enableAutoSizing").invoke()
                    ? l.method<number>("get_fontSizeMax").invoke()
                    : l.method<number>("get_fontSize").invoke();
                l.method("set_fontSizeMax", 1).invoke(sz as any);
                l.method("set_fontSizeMin", 1).invoke(Math.max(8, sz * 0.4) as any);
                l.method("set_enableAutoSizing", 1).invoke(true as any);
                l.method("set_textWrappingMode", 1).invoke(NO_WRAP as any);
            }
        });
    }
    if (textFitted.size > 50000) textFitted.clear();
    if (screenSeen.size > 5000) screenSeen.clear();
    if (marqueeNext.size > 5000) marqueeNext.clear();
}
