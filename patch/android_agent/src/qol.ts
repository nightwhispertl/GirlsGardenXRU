// Optional QoL patches (off by default in config.json): Demosaic & UninterruptedVoice.
import { cls, tryCls } from "./game.js";
import * as log from "./log.js";

const NEUTRAL_KEYWORD = "GGX_RUPATCH_NO_MOSAIC";

export function demosaic(): void {
    const feature = tryCls("Assembly-CSharp", "Assets.CustomRendererFeatures.MosaicRendererFeature");
    if (!feature) return;
    const neutralize = (f: Il2Cpp.Object) => {
        const settings = f.tryField<Il2Cpp.Object>("passSettings")?.value;
        if (!settings || settings.isNull()) return;
        const field = settings.tryField<Il2Cpp.String>("Keyword") ?? settings.tryField<Il2Cpp.String>("<Keyword>k__BackingField");
        const cur = field ? field.value : settings.method<Il2Cpp.String>("get_Keyword").invoke();
        const kw = cur.isNull() ? null : cur.content;
        if (kw === NEUTRAL_KEYWORD) return;
        if (field) field.value = Il2Cpp.string(NEUTRAL_KEYWORD);
        else settings.method("set_Keyword").invoke(Il2Cpp.string(NEUTRAL_KEYWORD));
        log.info(`Demosaic: disabled mosaic keyword "${kw}".`);
    };
    feature.method("Create").implementation = function (this: any) {
        this.method("Create").invoke();
        try { neutralize(this); } catch (e) { log.errorOf("demosaic", e); }
    };
    try {
        const all = cls("UnityEngine.CoreModule", "UnityEngine.Resources")
            .method<Il2Cpp.Array<Il2Cpp.Object>>("FindObjectsOfTypeAll", 1)
            .overload("System.Type")
            .invoke(feature.type.object);
        for (let i = 0; i < all.length; i++) neutralize(all.get(i));
    } catch (e) {
        log.errorOf("demosaic scan", e);
    }
}

export function uninterruptedVoice(): void {
    let inScenario = false;
    const controller = cls("GameUi", "Assets.GameUi.Scenario.ScenarioController");
    const refresh = controller.methods.find(m => m.name === "Refresh" && m.parameterCount === 0 && m.returnType.name === "System.Void");
    if (refresh) {
        refresh.implementation = function (this: any) {
            this.method("Refresh", 0).invoke();
            inScenario = true;
        };
    }
    controller.method("StartPlayVoices").implementation = function (this: any, ...args: any[]) {
        const r = this.method("StartPlayVoices").invoke(...args);
        inScenario = true;
        return r;
    };
    cls("GameUi", "Assets.GameUi.Scenario.ScenarioComponent").method("OnDisable").implementation = function (this: any) {
        this.method("OnDisable").invoke();
        if (!inScenario) return;
        inScenario = false;
        try {
            const audio = (this as Il2Cpp.Object).method<Il2Cpp.Object>("get_AudioManager").invoke();
            if (!audio.isNull()) audio.method("StopVoice").invoke();
        } catch (e) {
            log.errorOf("voice", e);
        }
    };
    cls("Externals", "Assets.GameUi.Externals.AudioManager").method("StopVoice").implementation = function (this: any, ...args: any[]) {
        if (inScenario) return;
        return this.method("StopVoice").invoke(...args);
    };
    log.info("UninterruptedVoice enabled.");
}
