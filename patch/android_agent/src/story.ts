// Direct port of ScenarioPatches.cs:
// 1. ScenarioController.GenerateFrames -> whole-scene alignment + updates PhraseConfiguration, TextViewModel, SentenceViewModel, Choices
// 2. ScenarioTextComponent.Apply / ApplySentence -> UI render safety net
// 3. ScenarioPhraseConfiguration.ConvertStringToDisplay & ScenarioService.ReplaceUsernamePlaceholder
import { ctx } from "./ctx.js";
import { cls, str, tryCls } from "./game.js";
import * as log from "./log.js";
import { formatScenarioLine, hasCyrillic } from "./store.js";

function formatLine(ru: string): string {
    return formatScenarioLine(ru, ctx.settings.LineBreaks === "Strip");
}

const PLACEHOLDER_RE = /%username[a-z]*%/gi;
let cachedService: Il2Cpp.Object | null = null;
let cachedUserName: string | null = null;
let inInternalProbe = false;

export function captureUserName(raw: string | null): void {
    if (!raw) return;
    const t = raw.trim();
    if (!t || t.length > 32 || /%user/i.test(t)) return;
    cachedUserName = t;
}

function captureService(svc: Il2Cpp.Object | null | undefined): void {
    if (!svc || svc.isNull()) return;
    cachedService = svc;
    if (cachedUserName || inInternalProbe) return;
    inInternalProbe = true;
    try {
        const probe = "%usernameusernameuserna%";
        const res = str(svc.method("ReplaceUsernamePlaceholder").invoke(Il2Cpp.string(probe)));
        if (res && res !== probe && !/%user/i.test(res)) {
            cachedUserName = res;
        }
    } catch { } finally {
        inInternalProbe = false;
    }
}

export function resolveUserNameText(text: string, ctrl?: Il2Cpp.Object | null): string {
    if (!text || text.toLowerCase().indexOf("%username") < 0) return text;
    try {
        let svc: Il2Cpp.Object | null | undefined = null;
        if (ctrl && !ctrl.isNull()) {
            svc = ctrl.tryMethod<Il2Cpp.Object>("get_scenarioService")?.invoke()
                ?? ctrl.tryField<Il2Cpp.Object>("scenarioService")?.value;
        }
        if (!svc || svc.isNull()) svc = cachedService;
        if (svc && !svc.isNull()) {
            captureService(svc);
            inInternalProbe = true;
            try {
                const out = str(svc.method("ReplaceUsernamePlaceholder").invoke(Il2Cpp.string(text)));
                if (out && out.toLowerCase().indexOf("%username") < 0) return out;
            } finally {
                inInternalProbe = false;
            }
        }
    } catch { }
    if (cachedUserName) {
        return text.replace(PLACEHOLDER_RE, cachedUserName);
    }
    return text;
}

function resolveUserName(ctrl: Il2Cpp.Object | null, text: string): string {
    return resolveUserNameText(text, ctrl);
}

function setFieldOrProp(obj: Il2Cpp.Object, prop: string, val: string): void {
    const setter = obj.class.tryMethod(`set_${prop}`, 1);
    if (setter) {
        obj.method(`set_${prop}`, 1).invoke(Il2Cpp.string(val));
        return;
    }
    const f = obj.tryField<Il2Cpp.String>(`<${prop}>k__BackingField`) ?? obj.tryField<Il2Cpp.String>(prop);
    if (f) f.value = Il2Cpp.string(val);
}

let inGenerateFrames = false;

export function install(): void {
    // 1. Whole-scene alignment on ScenarioController.GenerateFrames
    const ctrlCls = cls("GameUi", "Assets.GameUi.Scenario.ScenarioController");
    const genFrames = ctrlCls.tryMethod("GenerateFrames");
    log.info(`Story: ScenarioController.GenerateFrames=${genFrames ? `found(${genFrames.parameterCount} args)` : "NOT FOUND"}`);
    if (genFrames) {
        genFrames.implementation = function (this: any, ...args: any[]) {
            inGenerateFrames = true;
            let res: Il2Cpp.Array<Il2Cpp.Object>;
            try {
                res = this.method("GenerateFrames").invoke(...args) as Il2Cpp.Array<Il2Cpp.Object>;
            } finally {
                inGenerateFrames = false;
            }
            try {
                if (!res || res.isNull() || res.length === 0) return res;
                const store = ctx.store;
                store.reloadIfChanged();
                const ctrl = this as Il2Cpp.Object;
                try {
                    const svc = ctrl.tryMethod<Il2Cpp.Object>("get_scenarioService")?.invoke()
                        ?? ctrl.tryField<Il2Cpp.Object>("scenarioService")?.value;
                    captureService(svc);
                } catch { }

                const frames: Il2Cpp.Object[] = [];
                const phrases: (Il2Cpp.Object | null)[] = [];
                const rawTexts: string[] = [];

                for (let i = 0; i < res.length; i++) {
                    const frame = res.get(i);
                    if (!frame || frame.isNull()) continue;
                    const ph = frame.method<Il2Cpp.Object>("get_PhraseConfiguration").invoke();
                    const hasPh = ph && !ph.isNull();
                    const tv = frame.method<Il2Cpp.Object>("get_Text").invoke();
                    const hasTv = tv && !tv.isNull();

                    if (hasPh) {
                        const sp = str(ph.method("get_SpeakerName").invoke());
                        if (sp) {
                            const spRu = store.translateNameWithTags(sp);
                            if (spRu !== sp) setFieldOrProp(ph, "SpeakerName", spRu);
                            const dsp = str(ph.tryMethod("get_DisplaySpeakerName")?.invoke());
                            if (dsp) setFieldOrProp(ph, "DisplaySpeakerName", resolveUserName(ctrl, spRu));
                        }
                        const tm = str(ph.method("get_TeamName").invoke());
                        if (tm) {
                            const tmRu = store.translateNameWithTags(tm);
                            if (tmRu !== tm) setFieldOrProp(ph, "TeamName", tmRu);
                            const dtm = str(ph.tryMethod("get_DisplayTeamName")?.invoke());
                            if (dtm) setFieldOrProp(ph, "DisplayTeamName", resolveUserName(ctrl, tmRu));
                        }
                    }

                    if (hasTv) {
                        const nm = str(tv.method("get_Name").invoke());
                        if (nm) {
                            const nRu = store.translateNameWithTags(nm);
                            if (nRu !== nm) setFieldOrProp(tv, "Name", nRu);
                        }
                        const aff = str(tv.method("get_Affiliation").invoke());
                        if (aff) {
                            const aRu = store.translateNameWithTags(aff);
                            if (aRu !== aff) setFieldOrProp(tv, "Affiliation", aRu);
                        }
                    }

                    // Choices
                    try {
                        const ch = frame.method<Il2Cpp.Object>("get_Choice").invoke();
                        if (ch && !ch.isNull()) {
                            const sels = ch.method<Il2Cpp.Array<Il2Cpp.Object>>("get_Selections").invoke();
                            if (sels && !sels.isNull()) {
                                for (let c = 0; c < sels.length; c++) {
                                    const sel = sels.get(c);
                                    if (!sel || sel.isNull()) continue;
                                    const ct = str(sel.method("get_Text").invoke());
                                    if (!ct) continue;
                                    const cRu = store.translateStory(ct);
                                    if (cRu !== ct) setFieldOrProp(sel, "Text", resolveUserName(ctrl, formatLine(cRu)));
                                }
                            }
                        }
                    } catch { }

                    let t = hasPh ? str(ph.method("get_Text").invoke()) : null;
                    if (!t && hasTv) {
                        const sent = tv.method<Il2Cpp.Object>("get_Sentence").invoke();
                        if (sent && !sent.isNull()) t = str(sent.method("get_Text").invoke());
                    }
                    if (t) {
                        frames.push(frame);
                        phrases.push(hasPh ? ph : null);
                        rawTexts.push(t);
                    }
                }

                if (rawTexts.length > 0) {
                    const { results, anchors, gapFilled, delta } = store.alignScene(rawTexts);
                    let applied = 0, vm = 0, missed = 0;
                    for (let i = 0; i < frames.length; i++) {
                        let ru = results[i];
                        if (!ru) {
                            const fb = store.translateStory(rawTexts[i]);
                            if (fb !== rawTexts[i]) ru = fb;
                        }
                        if (!ru) ru = store.translateShort(rawTexts[i]);
                        if (!ru) {
                            const t = rawTexts[i];
                            if (t && /[A-Za-z]{3}/.test(t)) {
                                missed++;
                                if (missed <= 60) log.info(`UNTRANSLATED[${i}/${rawTexts.length}]: ${t.replace(/\n/g, " ")}`);
                            }
                            continue;
                        }
                        const formatted = formatLine(ru);
                        const resolved = resolveUserName(ctrl, formatted);
                        const ph = phrases[i];
                        if (ph) {
                            setFieldOrProp(ph, "Text", formatted);
                            setFieldOrProp(ph, "DisplayText", resolved);
                        }
                        const tv = frames[i].method<Il2Cpp.Object>("get_Text").invoke();
                        if (tv && !tv.isNull()) {
                            const sent = tv.method<Il2Cpp.Object>("get_Sentence").invoke();
                            if (sent && !sent.isNull()) {
                                setFieldOrProp(sent, "Text", resolved);
                                sent.tryMethod("set_ContainsRuby", 1)?.invoke(false as any);
                                vm++;
                            }
                        }
                        applied++;
                    }
                    log.info(`ScenarioAlign: aligned ${applied}/${rawTexts.length} lines, untranslated=${missed} (vm=${vm}, anchors=${anchors}, gapFilled=${gapFilled}, delta=${delta})`);
                }
            } catch (e) {
                log.errorOf("ScenarioController.GenerateFrames", e);
            }
            return res;
        };
    }

    // 2. ScenarioTextComponent safety net
    const textComp = tryCls("GameUi", "Assets.GameUi.Scenario.Text.ScenarioTextComponent");
    if (textComp) {
        const applyM = textComp.tryMethod("Apply", 1);
        if (applyM) {
            applyM.implementation = function (this: any, model: any) {
                try {
                    const m = model as Il2Cpp.Object;
                    if (m && !m.isNull()) {
                        const store = ctx.store;
                        const nm = str(m.method("get_Name").invoke());
                        if (nm) {
                            const nRu = resolveUserNameText(store.translateNameWithTags(nm));
                            if (nRu !== nm) setFieldOrProp(m, "Name", nRu);
                        }
                        const aff = str(m.method("get_Affiliation").invoke());
                        if (aff) {
                            const aRu = resolveUserNameText(store.translateNameWithTags(aff));
                            if (aRu !== aff) setFieldOrProp(m, "Affiliation", aRu);
                        }
                        const sent = m.method<Il2Cpp.Object>("get_Sentence").invoke();
                        if (sent && !sent.isNull()) {
                            const st = str(sent.method("get_Text").invoke());
                            if (st) {
                                const ru = store.translateStory(st);
                                let next = ru !== st ? formatLine(ru) : (hasCyrillic(st) ? formatLine(st) : st);
                                next = resolveUserNameText(next);
                                if (next !== st) {
                                    setFieldOrProp(sent, "Text", next);
                                    sent.tryMethod("set_ContainsRuby", 1)?.invoke(false as any);
                                }
                            }
                        }
                    }
                } catch (e) {
                    log.errorOf("ScenarioTextComponent.Apply", e);
                }
                return this.method("Apply", 1).invoke(model);
            };
        }
        const applySent = textComp.tryMethod("ApplySentence", 1);
        if (applySent) {
            applySent.implementation = function (this: any, sentence: any) {
                try {
                    const s = sentence as Il2Cpp.Object;
                    if (s && !s.isNull()) {
                        const st = str(s.method("get_Text").invoke());
                        if (st) {
                            const ru = ctx.store.translateStory(st);
                            let next = ru !== st ? formatLine(ru) : (hasCyrillic(st) ? formatLine(st) : st);
                            next = resolveUserNameText(next);
                            if (next !== st) {
                                setFieldOrProp(s, "Text", next);
                                s.tryMethod("set_ContainsRuby", 1)?.invoke(false as any);
                            }
                        }
                    }
                } catch (e) {
                    log.errorOf("ScenarioTextComponent.ApplySentence", e);
                }
                return this.method("ApplySentence", 1).invoke(sentence);
            };
        }
    }

    // 3. PhraseConfiguration.ConvertStringToDisplay
    const phrase = cls("GameUi", "Assets.GameUi.Scenario.Configuration.ScenarioPhraseConfiguration");
    phrase.method("ConvertStringToDisplay").implementation = function (this: any, service: any) {
        if (!inGenerateFrames) {
            try {
                const ph = this as Il2Cpp.Object;
                const store = ctx.store;
                const text = str(ph.method("get_Text").invoke());
                if (text) {
                    const ru = store.translateStory(text);
                    if (ru !== text) setFieldOrProp(ph, "Text", formatLine(ru));
                }
                for (const prop of ["SpeakerName", "TeamName"]) {
                    const v = str(ph.method(`get_${prop}`).invoke());
                    if (!v) continue;
                    const ru = store.translateNameWithTags(v);
                    if (ru !== v) setFieldOrProp(ph, prop, ru);
                }
            } catch (e) {
                log.errorOf("ConvertStringToDisplay", e);
            }
        }
        return this.method("ConvertStringToDisplay").invoke(service);
    };

    // 4. ScenarioService.ReplaceUsernamePlaceholder
    const svcCls = cls("GameUi", "Assets.GameUi.Services.ScenarioService");
    svcCls.method("ReplaceUsernamePlaceholder").implementation = function (this: any, text: any) {
        let value = text;
        if (!inInternalProbe) {
            captureService(this as Il2Cpp.Object);
            if (!inGenerateFrames) {
                try {
                    const t = str(text);
                    if (t) {
                        // exact matches only: this method also receives non-story strings,
                        // fuzzy guessing here produced random wrong lines
                        const ru = ctx.store.translateExact(t);
                        if (ru !== t) value = Il2Cpp.string(formatLine(ru));
                    }
                } catch (e) {
                    log.errorOf("ReplaceUsernamePlaceholder", e);
                }
            }
        }
        return this.method("ReplaceUsernamePlaceholder").invoke(value);
    };

    log.info("Story hooks installed.");
}
