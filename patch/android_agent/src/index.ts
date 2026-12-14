// GGX RU Patch for Android — Frida Gadget IL2CPP Agent
// Bundled offline inside APK (lib/arm64-v8a/):
//   libggxru.so         Frida Gadget arm64
//   libggxru.config.so  Gadget script config (no network port)
//   libggxru-agent.so   Compiled JS agent (this file)
//   libggxru-pack.so    Gzipped ru_pack.json (all 93,990 story + 65K master + UI)
//   libggxru-font.so    Ubuntu-Bold.ttf proportional bold Cyrillic font
//   libggxru-sprites.so ZIP archive of all 94 localized Russian PNG sprites + dc_signatures.json
//
// Optional override without rebuilding APK:
//   Place ru_pack.json (or ru_pack.json.gz) in Android/data/<package>/files/ggxru/
import "frida-il2cpp-bridge";
import { ctx, loadSettings, VERSION } from "./ctx.js";
import * as fontfix from "./fontfix.js";
import * as fs from "./fs.js";
import { every, startTicking } from "./game.js";
import * as log from "./log.js";
import * as master from "./master.js";
import * as qol from "./qol.js";
import * as spritefix from "./spritefix.js";
import { RuStore } from "./store.js";
import * as story from "./story.js";
import * as ui from "./ui.js";
import * as overlay from "./overlay.js";
import * as updater from "./updater.js";

// Look up native lib dir before entering Il2Cpp main thread (avoids linker deadlock)
log.info(`GGX RU Patch Android agent starting (Frida ${Frida.version})...`);
let LIB_DIR = "";
try {
    LIB_DIR = fs.libDir();
    log.info(`GGX RU Patch libDir=${LIB_DIR}`);
} catch (e) {
    log.errorOf("fs.libDir", e);
}

function step(name: string, fn: () => void): void {
    try {
        fn();
    } catch (e) {
        log.errorOf(name, e);
    }
}

Il2Cpp.perform(() => {
    const app = Il2Cpp.application;
    ctx.libDir = LIB_DIR;
    ctx.base = `${app.dataPath}/ggxru`;
    fs.mkdirs(ctx.base);
    log.openLogFile(`${ctx.base}/log.txt`);
    log.info(`GGX RU Patch for Android ${VERSION}: ${app.identifier} ${app.version}, Unity ${Il2Cpp.unityVersion}, libDir=${LIB_DIR}`);

    ctx.settings = loadSettings(`${ctx.base}/config.json`);

    // Install SpriteFix FIRST (<50 ms) BEFORE loading the 45 MB translation pack so the
    // boot Caution disclaimer (img_game_caution) and Tap to Start are replaced on frame 1!
    step("spritefix", spritefix.install);

    step("updater.prune", updater.pruneStaleExternalPack);
    ctx.store = new RuStore(ctx.base, `${LIB_DIR}/libggxru-pack.so`);
    step("store", () => ctx.store.reload());

    step("story", story.install);
    step("ui", ui.install);
    if (ctx.settings.Demosaic) step("demosaic", qol.demosaic);
    if (ctx.settings.UninterruptedVoice) step("voice", qol.uninterruptedVoice);

    let uiSwept = false;
    const boot = Date.now();
    const early = () => Date.now() - boot < 45000;   // title / Tap to Start / first menus: react fast
    every(0, "index", () => { ctx.store.indexStep(4); });
    let nextFont = 0;
    every(0.25, "fontfix", () => {
        const now = Date.now();
        if (now < nextFont) return;
        nextFont = now + (early() ? 250 : 1000);
        fontfix.tick();
        if (!uiSwept) {
            uiSwept = true;
            ui.sweepActive();
        }
    });
    every(0, "master", master.tick);
    step("updater", () => updater.schedule(6000)); // early: the game's own "update available" popup shows right after start
    every(0.5, "updater", updater.tick);
    every(0, "overlay", overlay.tick);
    if (ctx.settings.SpriteFix) {
        every(0, "sprites-pending", spritefix.flushPending);
        let nextSpr = 0;
        every(0.2, "spritefix", () => {
            const now = Date.now();
            if (now < nextSpr) return;
            nextSpr = now + (early() ? 200 : 500);
            spritefix.tick();
        });
    }
    if (ctx.settings.FitUiLabels) every(1.0, "textfit", ui.tickTextFit);

    step("tick", startTicking);
    log.info("GGX RU Patch for Android loaded!");
}, "main").catch(e => log.errorOf("startup", e));
