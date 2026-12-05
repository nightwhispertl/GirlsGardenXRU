// Fast frame-budgeted direct-memory MasterData walker (port of MasterText.cs + MLGG-EnTL-Android arm64 layout).
// Walks all MemoryDB tables including string fields, string[] arrays, AND nested T[] object arrays
// (e.g. SkillMaster.Descriptions) using il2cpp_gc_wbarrier_set_field in 6 ms frame slices.
import { ctx } from "./ctx.js";
import { cls } from "./game.js";
import * as log from "./log.js";
import { normalize, type RuStore } from "./store.js";

const BUDGET_MS = 6;
const CHECK_EVERY_MS = 4000;
const STRING_LENGTH = 16;
const STRING_CHARS = 20;
const ARRAY_LENGTH = 24;
const ARRAY_DATA = 32;

const SKIP_SUBSTRINGS = [
    "id", "asset", "path", "url", "key", "code", "icon", "image",
    "voice", "sound", "bgm", "prefab", "tag", "hash", "version",
];

function isSafeTextProp(name: string): boolean {
    if (!name || name.startsWith("_")) return false;
    const low = name.toLowerCase();
    for (const bad of SKIP_SUBSTRINGS) {
        if (low === bad || low.endsWith(bad)) return false;
    }
    return true;
}

let wbarrierFn: NativeFunction<void, [NativePointerValue, NativePointerValue, NativePointerValue]> | null = null;
function wbarrier(obj: NativePointer, at: NativePointer, value: NativePointer): void {
    wbarrierFn ??= new NativeFunction(
        Il2Cpp.module.getExportByName("il2cpp_gc_wbarrier_set_field"),
        "void",
        ["pointer", "pointer", "pointer"]
    );
    wbarrierFn(obj, at, value);
}

function readString(p: NativePointer): string | null {
    if (p.isNull()) return null;
    const len = p.add(STRING_LENGTH).readS32();
    if (len <= 0 || len > 65536) return null;
    return p.add(STRING_CHARS).readUtf16String(len);
}

const newString = (s: string) => Il2Cpp.string(s).handle;

interface Slot {
    offset: number | null;
    getter?: string;
    setter?: string;
}

function getRef(obj: NativePointer, s: Slot): NativePointer {
    if (s.offset !== null) return obj.add(s.offset).readPointer();
    const v = new Il2Cpp.Object(obj).method<any>(s.getter!, 0).invoke();
    return v === null || v.isNull() ? NULL : (v as Il2Cpp.Object).handle;
}

function setRef(obj: NativePointer, s: Slot, value: NativePointer): void {
    if (s.offset !== null) wbarrier(obj, obj.add(s.offset), value);
    else new Il2Cpp.Object(obj).method(s.setter!, 1).invoke(new Il2Cpp.String(value));
}

function lookup(store: RuStore, val: string | null): string | null {
    if (!val) return null;
    let ru = store.master.get(val);
    if (ru !== undefined && ru !== val) return ru;
    const norm = normalize(val);
    if (norm !== val) {
        ru = store.master.get(norm);
        if (ru !== undefined && ru !== val) return ru;
    }
    return null;
}

interface FieldDesc {
    kind: "str" | "strArr" | "nestedArr";
    slot: Slot;
    childSlots?: Slot[];
}

function slotForProp(klass: Il2Cpp.Class, propName: string): Slot | null {
    for (let c: Il2Cpp.Class | null = klass; c !== null; c = c.parent) {
        const f = c.tryField(`<${propName}>k__BackingField`) ?? c.tryField(propName);
        if (f && !f.isStatic) return { offset: f.offset };
        const g = c.tryMethod(`get_${propName}`, 0);
        const s = c.tryMethod(`set_${propName}`, 1);
        if (g && s) return { offset: null, getter: g.name, setter: s.name };
    }
    return null;
}

function discoverFields(entity: Il2Cpp.Class): FieldDesc[] {
    const out: FieldDesc[] = [];
    const seen = new Set<string>();

    for (let c: Il2Cpp.Class | null = entity; c !== null; c = c.parent) {
        for (const m of c.methods) {
            if (m.isStatic || !m.name.startsWith("get_") || m.parameterCount !== 0) continue;
            const prop = m.name.substring(4);
            if (seen.has(prop) || !isSafeTextProp(prop)) continue;
            seen.add(prop);

            const tname = m.returnType.name;
            if (tname === "System.String") {
                const s = slotForProp(entity, prop);
                if (s) out.push({ kind: "str", slot: s });
            } else if (tname === "System.String[]") {
                const s = slotForProp(entity, prop);
                if (s) out.push({ kind: "strArr", slot: s });
            } else if (tname.endsWith("[]")) {
                try {
                    const elem = m.returnType.class.elementClass;
                    if (!elem || elem.isValueType) continue;
                    const childSlots: Slot[] = [];
                    for (const f of elem.fields) {
                        if (f.isStatic || f.type.name !== "System.String") continue;
                        const fn = f.name.replace(/^<(.+)>k__BackingField$/, "$1");
                        if (isSafeTextProp(fn)) childSlots.push({ offset: f.offset });
                    }
                    if (childSlots.length > 0) {
                        const s = slotForProp(entity, prop);
                        if (s) out.push({ kind: "nestedArr", slot: s, childSlots });
                    }
                } catch { }
            }
        }
    }
    return out;
}

interface Rows {
    count: (t: NativePointer) => number;
    item: (t: NativePointer, i: number) => NativePointer;
}
const rowsByClass = new Map<string, Rows>();

function rowsOf(table: Il2Cpp.Object): Rows {
    const key = table.class.handle.toString();
    let rows = rowsByClass.get(key);
    if (rows) return rows;
    const count = table.method("get_Count", 0);
    const item = table.method("get_Item", 1).overload("System.Int32");
    const countFn = new NativeFunction(count.virtualAddress, "int", ["pointer", "pointer"]);
    const itemFn = new NativeFunction(item.virtualAddress, "pointer", ["pointer", "int", "pointer"]);
    const countInfo = count.handle, itemInfo = item.handle;
    rows = {
        count: t => countFn(t, countInfo) as number,
        item: (t, i) => itemFn(t, i, itemInfo) as NativePointer,
    };
    rowsByClass.set(key, rows);
    return rows;
}

class Table {
    seen = "";
    constructor(readonly name: string, readonly getterName: string, readonly fields: FieldDesc[]) { }

    fetch(db: Il2Cpp.Object): Il2Cpp.Object | null {
        const t = db.method<Il2Cpp.Object>(this.getterName, 0).invoke();
        return t.isNull() ? null : t;
    }

    state(table: Il2Cpp.Object, rows: Rows): string {
        const n = rows.count(table.handle);
        return n === 0 ? "" : `${table.handle}:${n}:${rows.item(table.handle, 0)}:${rows.item(table.handle, n - 1)}`;
    }
}

function memoryTableEntity(klass: Il2Cpp.Class): Il2Cpp.Class | null {
    for (let c: Il2Cpp.Class | null = klass; c !== null; c = c.parent)
        if (c.name.startsWith("MemoryTable") && c.generics.length === 1) return c.generics[0];
    return null;
}

function discoverAllTables(): Table[] {
    const db = cls("Api", "Assets.Api.MemoryDB.MemoryDB");
    const found: Table[] = [];
    for (const m of db.methods) {
        if (m.isStatic || !m.name.startsWith("get_") || m.parameterCount !== 0) continue;
        let entity: Il2Cpp.Class | null = null;
        try {
            entity = memoryTableEntity(m.returnType.class);
        } catch {
            continue;
        }
        if (!entity) continue;
        const fields = discoverFields(entity);
        if (fields.length > 0) found.push(new Table(entity.name, m.name, fields));
    }
    return found;
}

function swapRow(obj: NativePointer, fields: FieldDesc[], store: RuStore): number {
    let swapped = 0;
    for (const f of fields) {
        if (f.kind === "str") {
            const ru = lookup(store, readString(getRef(obj, f.slot)));
            if (ru !== null) {
                setRef(obj, f.slot, newString(ru));
                swapped++;
            }
        } else if (f.kind === "strArr") {
            const arr = getRef(obj, f.slot);
            if (arr.isNull()) continue;
            const n = arr.add(ARRAY_LENGTH).readU64().toNumber();
            for (let i = 0; i < n; i++) {
                const at = arr.add(ARRAY_DATA + i * Process.pointerSize);
                const ru = lookup(store, readString(at.readPointer()));
                if (ru !== null) {
                    wbarrier(arr, at, newString(ru));
                    swapped++;
                }
            }
        } else if (f.kind === "nestedArr" && f.childSlots) {
            const arr = getRef(obj, f.slot);
            if (arr.isNull()) continue;
            const n = arr.add(ARRAY_LENGTH).readU64().toNumber();
            for (let i = 0; i < n; i++) {
                const elem = arr.add(ARRAY_DATA + i * Process.pointerSize).readPointer();
                if (elem.isNull()) continue;
                for (const cs of f.childSlots) {
                    const ru = lookup(store, readString(getRef(elem, cs)));
                    if (ru !== null) {
                        setRef(elem, cs, newString(ru));
                        swapped++;
                    }
                }
            }
        }
    }
    return swapped;
}

let revision = -1;
let tables: Table[] = [];
let pass: {
    t: number;
    row: number;
    table: NativePointer | null;
    swapped: number;
    walked: number;
    started: number;
    work: number;
} | null = null;
let nextCheck = 0;
let dbInstance: Il2Cpp.Method<Il2Cpp.Object> | null = null;

export function tick(): void {
    const now = Date.now();
    const store = ctx.store;
    if (pass === null) {
        if (now < nextCheck) return;
        nextCheck = now + CHECK_EVERY_MS;
        store.reloadIfChanged();
        if (revision !== store.revision) {
            revision = store.revision;
            tables = discoverAllTables();
            log.info(`MasterText: discovered ${tables.length} tables to watch.`);
        }
        if (tables.length === 0 || store.master.size === 0) return;
        pass = { t: 0, row: 0, table: null, swapped: 0, walked: 0, started: now, work: 0 };
    }

    dbInstance ??= cls("Api", "Assets.Api.MemoryDB.MemoryDB").method<Il2Cpp.Object>("get_Instance");
    const db = dbInstance.invoke();
    if (db.isNull()) { pass = null; return; }

    const deadline = now + BUDGET_MS;
    while (pass.t < tables.length) {
        const t = tables[pass.t];
        try {
            const table = t.fetch(db);
            if (!table) { pass.t++; continue; }
            const rows = rowsOf(table);
            if (pass.table === null || !pass.table.equals(table.handle)) {
                const st = t.state(table, rows);
                if (st === "" || st === t.seen) {
                    pass.t++;
                    pass.table = null;
                    continue;
                }
                t.seen = st;
                pass.table = table.handle;
                pass.row = 0;
                pass.walked++;
            }
            const n = rows.count(table.handle);
            while (pass.row < n) {
                const obj = rows.item(table.handle, pass.row++);
                if (!obj.isNull()) pass.swapped += swapRow(obj, t.fields, store);
                if ((pass.row & 31) === 0 && Date.now() >= deadline) {
                    pass.work += Date.now() - now;
                    return;
                }
            }
        } catch (e) {
            log.errorOf(`master ${t.name}`, e);
        }
        pass.t++;
        pass.table = null;
    }

    pass.work += Date.now() - now;
    if (pass.swapped > 0) {
        log.info(`MasterText: ${pass.swapped} strings translated across ${pass.walked} table(s) (${pass.work} ms).`);
    }
    pass = null;
}
