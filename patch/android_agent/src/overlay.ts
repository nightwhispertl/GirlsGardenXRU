// Small in-game dialog drawn with Unity UI (no Java bridge): a full-screen dim layer that swallows taps,
// a panel with title / text and 1–2 buttons. Clicks: UI Buttons + polling EventSystem.currentSelectedGameObject on the Unity thread.
import { Handle } from "./gc.js";
import { alive, cls, findMethod } from "./game.js";
import * as log from "./log.js";

export type DialogSpec = { title: string; text: string; yes: string; no?: string | null; onYes: () => void; onNo?: () => void };

const CORE = "UnityEngine.CoreModule";
let root: Il2Cpp.Object | null = null;      // GameObject
let btnYes: Il2Cpp.Object | null = null;    // GameObject of the button
let btnNo: Il2Cpp.Object | null = null;
let spec: DialogSpec | null = null;
const queue: DialogSpec[] = [];
let pins: Handle[] = [];           // keep managed wrappers of our objects alive
let focusSince = 0;                // app focused continuously since (ms); 0 = not focused
let notBefore = 0;                 // do not (re)show before this time

function vec2(x: number, y: number): Il2Cpp.ValueType {
    const v = cls(CORE, "UnityEngine.Vector2").alloc().unbox();
    v.field<number>("x").value = x;
    v.field<number>("y").value = y;
    return v;
}

function color(r: number, g: number, b: number, a: number): Il2Cpp.ValueType {
    const c = cls(CORE, "UnityEngine.Color").alloc().unbox();
    c.field<number>("r").value = r; c.field<number>("g").value = g; c.field<number>("b").value = b; c.field<number>("a").value = a;
    return c;
}

function newGO(name: string, parent: Il2Cpp.Object | null): { go: Il2Cpp.Object; rt: Il2Cpp.Object } {
    const GO = cls(CORE, "UnityEngine.GameObject");
    const go = GO.alloc();
    go.method(".ctor").overload("System.String").invoke(Il2Cpp.string(name));
    const rt = add(go, cls(CORE, "UnityEngine.RectTransform"));
    if (parent) rt.method("SetParent").overload("UnityEngine.Transform", "System.Boolean").invoke(parent, false);
    return { go, rt };
}

function add(go: Il2Cpp.Object, klass: Il2Cpp.Class): Il2Cpp.Object {
    return go.method<Il2Cpp.Object>("AddComponent").overload("System.Type").invoke(klass.type.object);
}

/** anchors as fractions of the parent, offsets in reference pixels (1920x1080). */
function place(rt: Il2Cpp.Object, aMin: [number, number], aMax: [number, number], pos: [number, number], size: [number, number]): void {
    rt.method("set_anchorMin").invoke(vec2(aMin[0], aMin[1]));
    rt.method("set_anchorMax").invoke(vec2(aMax[0], aMax[1]));
    rt.method("set_pivot").invoke(vec2(0.5, 0.5));
    rt.method("set_anchoredPosition").invoke(vec2(pos[0], pos[1]));
    rt.method("set_sizeDelta").invoke(vec2(size[0], size[1]));
}

function image(parentRt: Il2Cpp.Object, name: string, c: Il2Cpp.ValueType, raycast: boolean): { go: Il2Cpp.Object; rt: Il2Cpp.Object } {
    const n = newGO(name, parentRt);
    const img = add(n.go, cls("UnityEngine.UI", "UnityEngine.UI.Image"));
    img.method("set_color").invoke(c);
    img.method("set_raycastTarget").invoke(raycast);
    return n;
}

let fontAsset: Il2Cpp.Object | null = null;
function findFont(): Il2Cpp.Object | null {
    if (fontAsset && !fontAsset.isNull()) return fontAsset;
    try {
        const fa = cls("Unity.TextMeshPro", "TMPro.TMP_FontAsset");
        const arr = cls(CORE, "UnityEngine.Resources").method<Il2Cpp.Array<Il2Cpp.Object>>("FindObjectsOfTypeAll", 1)
            .overload("System.Type").invoke(fa.type.object);
        let first: Il2Cpp.Object | null = null;
        for (let i = 0; i < arr.length; i++) {
            const f = arr.get(i);
            if (!f || f.isNull()) continue;
            const nm = (f.method<Il2Cpp.String>("get_name").invoke().content ?? "").toUpperCase();
            if (nm.indexOf("RODIN") >= 0) { fontAsset = f; return f; }
            if (!first) first = f;
        }
        fontAsset = first;
    } catch (e) { log.errorOf("overlay font", e); }
    return fontAsset;
}

function text(parentRt: Il2Cpp.Object, name: string, s: string, size: number, c: Il2Cpp.ValueType): { go: Il2Cpp.Object; rt: Il2Cpp.Object } {
    const n = newGO(name, parentRt);
    const t = add(n.go, cls("Unity.TextMeshPro", "TMPro.TextMeshProUGUI"));
    const f = findFont();
    if (f) t.method("set_font").invoke(f);
    t.method("set_fontSize").invoke(size);
    t.method("set_color").invoke(c);
    try { t.method("set_alignment").invoke(514); } catch { }        // TextAlignmentOptions.Center
    try { t.method("set_enableWordWrapping").invoke(true); } catch { }
    t.method("set_raycastTarget").invoke(false);
    t.method("set_text").invoke(Il2Cpp.string(s));
    return n;
}

function build(d: DialogSpec): void {
    const { go, rt } = newGO("GGXRU_Dialog", null);
    const canvas = add(go, cls("UnityEngine.UIModule", "UnityEngine.Canvas"));
    canvas.method("set_renderMode").invoke(0);          // ScreenSpaceOverlay
    canvas.method("set_sortingOrder").invoke(32000);
    const scaler = add(go, cls("UnityEngine.UI", "UnityEngine.UI.CanvasScaler"));
    scaler.method("set_uiScaleMode").invoke(1);         // ScaleWithScreenSize
    scaler.method("set_referenceResolution").invoke(vec2(1920, 1080));
    scaler.method("set_matchWidthOrHeight").invoke(0.5);
    add(go, cls("UnityEngine.UI", "UnityEngine.UI.GraphicRaycaster"));
    cls(CORE, "UnityEngine.Object").method("DontDestroyOnLoad").invoke(go);

    const dim = image(rt, "Dim", color(0, 0, 0, 0.65), true);          // swallows taps meant for the game
    place(dim.rt, [0, 0], [1, 1], [0, 0], [0, 0]);

    const lines = d.text.split("\n").length;
    const h = Math.min(980, 330 + lines * 44);
    const panel = image(rt, "Panel", color(0.12, 0.10, 0.20, 0.97), true);
    place(panel.rt, [0.5, 0.5], [0.5, 0.5], [0, 0], [1240, h]);
    const strip = image(panel.rt, "Strip", color(1, 0.28, 0.55, 1), false);
    place(strip.rt, [0, 1], [1, 1], [0, -4], [0, 8]);

    const title = text(panel.rt, "Title", d.title, 46, color(1, 1, 1, 1));
    place(title.rt, [0, 1], [1, 1], [0, -62], [-80, 70]);
    const body = text(panel.rt, "Body", d.text, 32, color(0.90, 0.88, 0.98, 1));
    place(body.rt, [0, 0], [1, 1], [0, 30], [-120, -260]);

    const mkBtn = (label: string, x: number, c: Il2Cpp.ValueType): Il2Cpp.Object => {
        const b = image(panel.rt, "Btn_" + label, c, true);
        place(b.rt, [0.5, 0], [0.5, 0], [x, 80], [440, 100]);
        // a real UI Button: the EventSystem selects it on tap, we poll the selection (no Input API needed)
        add(b.go, cls("UnityEngine.UI", "UnityEngine.UI.Button"));
        const t = text(b.rt, "Label", label, 38, color(1, 1, 1, 1));
        place(t.rt, [0, 0], [1, 1], [0, 0], [0, 0]);
        return b.go;
    };
    clearSelection();
    if (d.no) {
        btnYes = mkBtn(d.yes, -240, color(0.93, 0.30, 0.58, 1));
        btnNo = mkBtn(d.no, 240, color(0.33, 0.30, 0.45, 1));
    } else {
        btnYes = mkBtn(d.yes, 0, color(0.93, 0.30, 0.58, 1));
        btnNo = null;
    }
    root = go;
    pins = [go, btnYes, btnNo].filter(x => x !== null).map(x => Handle.of(x as Il2Cpp.Object));
}

function destroyUi(): void {
    try { if (root && alive(root.handle)) cls(CORE, "UnityEngine.Object").method("Destroy").overload("UnityEngine.Object").invoke(root); } catch { }
    for (const h of pins) h.free();
    pins = [];
    root = btnYes = btnNo = null;
}

function close(): void {
    destroyUi();
    spec = null;
}

function sceneName(): string {
    try {
        const sm = cls(CORE, "UnityEngine.SceneManagement.SceneManager");
        const sc = sm.method<Il2Cpp.ValueType>("GetActiveScene").invoke();
        return sc.method<Il2Cpp.String>("get_name").invoke().content ?? "?";
    } catch { return "?"; }
}

export function show(d: DialogSpec): void {
    queue.push(d);
}

function eventSystem(): Il2Cpp.Object | null {
    const es = cls("UnityEngine.UI", "UnityEngine.EventSystems.EventSystem").method<Il2Cpp.Object>("get_current").invoke();
    return es && !es.isNull() ? es : null;
}

function clearSelection(): void {
    try { eventSystem()?.method("SetSelectedGameObject").overload("UnityEngine.GameObject").invoke(new Il2Cpp.Object(NULL)); } catch { }
}

function selected(): NativePointer | null {
    const es = eventSystem();
    if (!es) return null;
    const g = es.method<Il2Cpp.Object>("get_currentSelectedGameObject").invoke();
    return g && !g.isNull() ? g.handle : null;
}

/** Call every frame on the Unity thread. */
export function tick(): void {
    try {
        const now = Date.now();
        // wait until the game has had focus for a few seconds (Ero Labs login / notice overlays steal it)
        let focused = true;
        try { focused = cls(CORE, "UnityEngine.Application").method<boolean>("get_isFocused").invoke(); } catch { }
        if (!focused) focusSince = 0; else if (focusSince === 0) focusSince = now;
        const settled = focusSince !== 0 && now - focusSince >= 4000 && now >= notBefore;

        if (spec && root && !alive(root.handle)) {
            // something wiped our dialog (scene reload, SDK overlay): show it again a bit later
            log.info(`overlay: "${spec.title}" was removed, re-showing later`);
            destroyUi();
            notBefore = now + 5000;
            return;
        }
        if (!spec) {
            if (queue.length === 0 || !settled) return;
            spec = queue.shift()!;
        }
        if (!root) {
            if (!settled) return;
            build(spec);
            log.info(`overlay: shown "${spec.title}" (scene ${sceneName()})`);
            return;
        }
        if (!focused) return;
        const sel = selected();
        if (!sel) return;
        const d = spec;
        if (btnYes && sel.equals(btnYes.handle)) { clearSelection(); close(); d.onYes(); }
        else if (btnNo && sel.equals(btnNo.handle)) { clearSelection(); close(); (d.onNo ?? (() => { }))(); }
    } catch (e) {
        log.errorOf("overlay", e);
        const d = spec;
        close();
        try { d?.onNo?.(); } catch { }
    }
}

export function openUrl(url: string): void {
    try { cls(CORE, "UnityEngine.Application").method("OpenURL").invoke(Il2Cpp.string(url)); }
    catch (e) { log.errorOf("openUrl", e); }
}
