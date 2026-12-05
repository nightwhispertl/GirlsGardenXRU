import * as fs from "./fs.js";
import * as log from "./log.js";
import type { RuStore } from "./store.js";

export const VERSION = "0.2.0-opt";

export interface Settings {
    LineBreaks: "Keep" | "Strip";
    FitUiLabels: boolean;
    Demosaic: boolean;
    UninterruptedVoice: boolean;
    FontFix: boolean;
    SpriteFix: boolean;
    UpdateCheck: boolean;
}

export const DEFAULT_SETTINGS: Settings = {
    LineBreaks: "Keep",
    FitUiLabels: true,
    Demosaic: false,
    UninterruptedVoice: false,
    FontFix: true,
    SpriteFix: true,
    UpdateCheck: true,
};

export function loadSettings(path: string): Settings {
    const out: Settings = { ...DEFAULT_SETTINGS };
    try {
        if (fs.exists(path)) {
            const raw = JSON.parse(File.readAllText(path));
            if (raw.LineBreaks === "Strip" || raw.LineBreaks === "Keep") out.LineBreaks = raw.LineBreaks;
            if (typeof raw.FitUiLabels === "boolean") out.FitUiLabels = raw.FitUiLabels;
            if (typeof raw.Demosaic === "boolean") out.Demosaic = raw.Demosaic;
            if (typeof raw.UninterruptedVoice === "boolean") out.UninterruptedVoice = raw.UninterruptedVoice;
            if (typeof raw.FontFix === "boolean") out.FontFix = raw.FontFix;
            if (typeof raw.SpriteFix === "boolean") out.SpriteFix = raw.SpriteFix;
            if (typeof raw.UpdateCheck === "boolean") out.UpdateCheck = raw.UpdateCheck;
        } else {
            File.writeAllText(path, JSON.stringify(out, null, 2) + "\n");
        }
    } catch (e) {
        log.warn(`config load failed, using defaults: ${e}`);
    }
    return out;
}

export const ctx = {
    base: "",
    libDir: "",
    settings: { ...DEFAULT_SETTINGS } as Settings,
    store: null as unknown as RuStore,
};
