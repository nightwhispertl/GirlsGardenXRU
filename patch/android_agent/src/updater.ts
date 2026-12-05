// In-game update check for the Android build:
//  - new translation pack  -> download into <persistent>/ggxru/ru_pack.json.gz, hot-reload, no reinstall
//  - new patch code (APK)  -> offer to open the APK download page
// Networking goes through Unity's UnityWebRequest (polled on the Unity main thread, never blocks),
// dialogs are native Android AlertDialogs via the Java bridge.
import Java from "frida-java-bridge";
import { PACK_VERSION, PAYLOAD_VERSION } from "./buildinfo.js";
import { ctx } from "./ctx.js";
import * as fs from "./fs.js";
import { Handle } from "./gc.js";
import * as log from "./log.js";

const MANIFEST_URLS = [
    "https://api.github.com/repos/nightwhispertl/GirlsGardenXRU/contents/manifest.json?ref=main",
    "https://raw.githubusercontent.com/nightwhispertl/GirlsGardenXRU/main/manifest.json",
];

export function cmpVersion(a: string, b: string): number {
    const pa = (a || "").split(/[.\-]/), pb = (b || "").split(/[.\-]/);
    for (let i = 0; i < Math.max(pa.length, pb.length); i++) {
        const x = pa[i] ?? "", y = pb[i] ?? "";
        const nx = parseInt(x, 10), ny = parseInt(y, 10);
        if (!isNaN(nx) && !isNaN(ny) && String(nx) === x && String(ny) === y) {
            if (nx !== ny) return nx < ny ? -1 : 1;
        } else if (x !== y) return x < y ? -1 : 1;
    }
    return 0;
}

// ------------------------------------------------------------------ external pack bookkeeping
export const extPackPath = () => `${ctx.base}/ru_pack.json.gz`;
const extVersionPath = () => `${ctx.base}/ru_pack.version`;

export function externalPackVersion(): string | null {
    try {
        if (!fs.exists(extPackPath()) || !fs.exists(extVersionPath())) return null;
        return File.readAllText(extVersionPath()).trim() || null;
    } catch { return null; }
}

/** Drop a downloaded pack that is not newer than the one inside the (re)installed APK. */
export function pruneStaleExternalPack(): void {
    const v = externalPackVersion();
    if (v !== null && cmpVersion(v, PACK_VERSION) <= 0) {
        log.info(`updater: external pack ${v} <= bundled ${PACK_VERSION}, removing it`);
        try { fs.remove(extPackPath()); } catch { }
        try { fs.remove(extVersionPath()); } catch { }
    }
}

export function currentPackVersion(): string {
    return externalPackVersion() ?? PACK_VERSION;
}

// ------------------------------------------------------------------ UnityWebRequest
type Req = { h: Handle; started: number; timeoutMs: number };
let UWR: Il2Cpp.Class | null = null;

function uwr(): Il2Cpp.Class {
    if (!UWR) UWR = Il2Cpp.domain.assembly("UnityEngine.UnityWebRequestModule").image.class("UnityEngine.Networking.UnityWebRequest");
    return UWR;
}

function startGet(url: string, accept: string | null, timeoutSec: number): Req {
    const get = uwr().method<Il2Cpp.Object>("Get").overload("System.String");
    const r = get.invoke(Il2Cpp.string(url));
    if (accept) r.method("SetRequestHeader").invoke(Il2Cpp.string("Accept"), Il2Cpp.string(accept));
    r.method("SetRequestHeader").invoke(Il2Cpp.string("User-Agent"), Il2Cpp.string("GGXRU-Android/" + PAYLOAD_VERSION));
    try { r.method("set_timeout").invoke(timeoutSec); } catch { }
    r.method("SendWebRequest").invoke();
    return { h: Handle.of(r), started: Date.now(), timeoutMs: timeoutSec * 1000 + 5000 };
}

/** null = still running; otherwise {ok, ...}. Frees the request when finished. */
function poll(q: Req, wantBytes: boolean): { ok: boolean; text?: string; bytes?: ArrayBuffer; err?: string } | null {
    const r = q.h.target;
    if (!r || r.isNull()) return { ok: false, err: "request lost" };
    if (!r.method<boolean>("get_isDone").invoke()) {
        if (Date.now() - q.started > q.timeoutMs) { try { r.method("Abort").invoke(); } catch { } }
        return null;
    }
    try {
        const err = r.method<Il2Cpp.String>("get_error").invoke();
        const code = Number(r.method<Int64>("get_responseCode").invoke());
        if ((err && !err.isNull() && err.content) || code >= 400) return { ok: false, err: `${code} ${err?.content ?? ""}` };
        const dh = r.method<Il2Cpp.Object>("get_downloadHandler").invoke();
        if (!wantBytes) return { ok: true, text: dh.method<Il2Cpp.String>("get_text").invoke().content ?? "" };
        const arr = dh.method<Il2Cpp.Array<number>>("get_data").invoke();
        const n = arr.length;
        const data = arr.handle.add(32).readByteArray(n)!; // Il2CppArray payload offset on arm64
        return { ok: true, bytes: data };
    } finally {
        try { r.method("Dispose").invoke(); } catch { }
        try { q.h.free(); } catch { }
    }
}

// ------------------------------------------------------------------ Android dialogs
let clsSeq = 0;
function jstr(s: string) { return Java.use("java.lang.String").$new(s); }

function activity(): any {
    const UP = Java.use("com.unity3d.player.UnityPlayer");
    return UP.currentActivity.value;
}

function dialog(title: string, message: string, yes: string, no: string | null, onYes: () => void, onNo?: () => void): void {
    try {
        Java.perform(() => {
            Java.scheduleOnMainThread(() => {
                try {
                    const mk = (fn: () => void) => {
                        const C = Java.registerClass({
                            name: `ggxru.Click${++clsSeq}`,
                            implements: [Java.use("android.content.DialogInterface$OnClickListener")],
                            methods: { onClick: function (_d: any, _w: number) { try { fn(); } catch (e) { log.errorOf("updater click", e); } } },
                        });
                        return C.$new();
                    };
                    const B = Java.use("android.app.AlertDialog$Builder");
                    const b = B.$new(activity());
                    b.setTitle.overload("java.lang.CharSequence").call(b, jstr(title));
                    b.setMessage.overload("java.lang.CharSequence").call(b, jstr(message));
                    b.setCancelable(false);
                    b.setPositiveButton.overload("java.lang.CharSequence", "android.content.DialogInterface$OnClickListener").call(b, jstr(yes), mk(onYes));
                    if (no) b.setNegativeButton.overload("java.lang.CharSequence", "android.content.DialogInterface$OnClickListener").call(b, jstr(no), mk(onNo ?? (() => { })));
                    b.show();
                } catch (e) { log.errorOf("updater dialog", e); }
            });
        });
    } catch (e) { log.errorOf("updater dialog", e); }
}

function openUrl(url: string): void {
    Java.perform(() => {
        Java.scheduleOnMainThread(() => {
            try {
                const Intent = Java.use("android.content.Intent");
                const Uri = Java.use("android.net.Uri");
                const i = Intent.$new("android.intent.action.VIEW", Uri.parse(url));
                i.addFlags(0x10000000); // FLAG_ACTIVITY_NEW_TASK
                activity().startActivity(i);
            } catch (e) { log.errorOf("updater openUrl", e); }
        });
    });
}

const bullets = (a: any): string => Array.isArray(a) && a.length ? "\n\n" + a.map((x: any) => "• " + String(x)).join("\n") : "";
const mb = (n: number) => n > 0 ? ` (${(n / 1048576).toFixed(1)} МБ)` : "";

// ------------------------------------------------------------------ state machine (driven by tick on the Unity thread)
type State =
    | { k: "wait"; at: number }
    | { k: "manifest"; req: Req; urlIdx: number }
    | { k: "ask" }
    | { k: "download"; req: Req; pack: any }
    | { k: "done" };

let st: State = { k: "done" };

export function schedule(delayMs: number): void {
    if (ctx.settings.UpdateCheck === false) { log.info("updater: disabled in config"); return; }
    pruneStaleExternalPack();
    st = { k: "wait", at: Date.now() + delayMs };
}

function startManifest(i: number): void {
    st = { k: "manifest", req: startGet(MANIFEST_URLS[i] + (MANIFEST_URLS[i].indexOf("?") >= 0 ? "&" : "?") + "t=" + Math.floor(Date.now() / 60000), i === 0 ? "application/vnd.github.raw" : null, 20), urlIdx: i };
}

function onManifest(text: string): void {
    const m = JSON.parse(text);
    const a = m?.android;
    if (!a) { st = { k: "done" }; return; }
    const apk = a.apk, pack = a.pack;
    if (apk?.payload && apk.payload !== PAYLOAD_VERSION && apk.url) {
        log.info(`updater: new APK payload ${apk.payload} (have ${PAYLOAD_VERSION})`);
        st = { k: "ask" };
        dialog("Обновление русификатора",
            "Вышла новая версия русской версии игры. Её нужно установить поверх текущей — прогресс и аккаунт сохранятся." + bullets(apk.changes),
            "Скачать", "Позже",
            () => { openUrl(apk.url); st = { k: "done" }; },
            () => { st = { k: "done" }; });
        return;
    }
    const have = currentPackVersion();
    if (pack?.version && pack.url && cmpVersion(pack.version, have) > 0) {
        log.info(`updater: new pack ${pack.version} (have ${have})`);
        st = { k: "ask" };
        dialog("Обновление перевода",
            `Доступен перевод ${pack.version}${mb(pack.size)}. Переустанавливать игру не нужно.` + bullets(pack.changes),
            "Обновить", "Позже",
            () => { st = { k: "download", req: startGet(pack.url, null, 300), pack }; },
            () => { st = { k: "done" }; });
        return;
    }
    log.info(`updater: up to date (pack ${have}, payload ${PAYLOAD_VERSION})`);
    st = { k: "done" };
}

function onPack(bytes: ArrayBuffer, pack: any): void {
    if (pack.size && bytes.byteLength !== pack.size) throw new Error(`размер ${bytes.byteLength} ≠ ${pack.size}`);
    if (pack.sha256) {
        try {
            const h = (globalThis as any).Checksum?.compute("sha256", bytes);
            if (h && h.toLowerCase() !== String(pack.sha256).toLowerCase()) throw new Error("контрольная сумма не совпала");
        } catch (e) { if (String(e).indexOf("контрольная") >= 0) throw e; }
    }
    const tmp = extPackPath() + ".tmp";
    fs.writeAllBytes(tmp, new Uint8Array(bytes));
    try { fs.remove(extPackPath()); } catch { }
    fs.move(tmp, extPackPath());
    File.writeAllText(extVersionPath(), String(pack.version));
    log.info(`updater: pack ${pack.version} saved (${bytes.byteLength} bytes), reloading`);
    ctx.store.reload();
}

export function tick(): void {
    try {
        switch (st.k) {
            case "wait":
                if (Date.now() >= st.at) startManifest(0);
                break;
            case "manifest": {
                const r = poll(st.req, false);
                if (!r) break;
                if (r.ok) onManifest(r.text ?? "");
                else if (st.urlIdx + 1 < MANIFEST_URLS.length) { log.warn(`updater: manifest ${r.err}, trying fallback`); startManifest(st.urlIdx + 1); }
                else { log.warn(`updater: manifest ${r.err}`); st = { k: "done" }; }
                break;
            }
            case "download": {
                const r = poll(st.req, true);
                if (!r) break;
                const pack = st.pack;
                st = { k: "done" };
                if (!r.ok) {
                    log.warn(`updater: download ${r.err}`);
                    dialog("Обновление перевода", "Не удалось скачать перевод. Попробуем снова при следующем запуске игры.", "OK", null, () => { });
                    break;
                }
                try {
                    onPack(r.bytes!, pack);
                    dialog("Перевод обновлён", `Установлен перевод ${pack.version}.` + bullets(pack.changes), "Отлично", null, () => { });
                } catch (e) {
                    log.errorOf("updater save", e);
                    dialog("Обновление перевода", "Не удалось установить перевод: " + e, "OK", null, () => { });
                }
                break;
            }
        }
    } catch (e) {
        log.errorOf("updater", e);
        st = { k: "done" };
    }
}
