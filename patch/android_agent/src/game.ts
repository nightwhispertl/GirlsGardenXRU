// Unity / IL2CPP reflection helpers and EventSystem.Update main-thread scheduler.
import "frida-il2cpp-bridge";
import * as log from "./log.js";

const clsCache = new Map<string, Il2Cpp.Class>();
export function cls(assembly: string, name: string): Il2Cpp.Class {
    const key = assembly + "|" + name;
    let c = clsCache.get(key);
    if (!c) {
        c = Il2Cpp.domain.assembly(assembly).image.class(name);
        clsCache.set(key, c);
    }
    return c;
}

export function tryCls(assembly: string, name: string): Il2Cpp.Class | null {
    return Il2Cpp.domain.tryAssembly(assembly)?.image.tryClass(name) ?? null;
}

export function str(value: any): string | null {
    const s = value as Il2Cpp.String;
    return s === null || s === undefined || s.isNull() ? null : s.content;
}

type Job = { every: number; next: number; run: () => void; name: string };
const jobs: Job[] = [];

export function every(seconds: number, name: string, fn: () => void): void {
    jobs.push({ every: seconds * 1000, next: 0, run: fn, name });
}

/**
 * Main-thread scheduler. Uses a plain Interceptor.attach on EventSystem.Update (onLeave)
 * instead of a frida-il2cpp-bridge `.implementation` replacement: no per-frame method lookup,
 * no argument marshalling, no JS->native re-invoke of the original.
 */
export function startTicking(): void {
    const update = cls("UnityEngine.UI", "UnityEngine.EventSystems.EventSystem").method("Update");
    let lastTick = 0;
    Interceptor.attach(update.virtualAddress, {
        onLeave() {
            const now = Date.now();
            if (now - lastTick < 8) return; // several EventSystems / very high fps: at most ~120 ticks/s
            lastTick = now;
            for (let i = 0; i < jobs.length; i++) {
                const job = jobs[i];
                if (now < job.next) continue;
                job.next = now + job.every;
                try {
                    job.run();
                } catch (e) {
                    log.errorOf(job.name, e);
                    job.next = now + 30000;
                }
            }
        },
    });
}

// ---------------------------------------------------------------------------
// Fast raw-memory helpers (arm64 IL2CPP object layout). They avoid the bridge's
// per-call reflection, which is what made the original agent so slow on phones.
// ---------------------------------------------------------------------------

export const STR_LEN = 16;
export const STR_CHARS = 20;
export const ARR_LEN = 24;
export const ARR_DATA = 32;

export function readStr(p: NativePointer): string | null {
    if (p.isNull()) return null;
    const len = p.add(STR_LEN).readS32();
    if (len <= 0) return len === 0 ? "" : null;
    if (len > 65536) return null;
    return p.add(STR_CHARS).readUtf16String(len);
}

export function arrLen(arr: NativePointer): number {
    return arr.isNull() ? 0 : arr.add(ARR_LEN).readU64().toNumber();
}

export function arrAt(arr: NativePointer, i: number): NativePointer {
    return arr.add(ARR_DATA + i * Process.pointerSize).readPointer();
}

/** Instance field offset (includes object header), searched through parents. */
export function fieldOffset(klass: Il2Cpp.Class, ...names: string[]): number {
    for (let c: Il2Cpp.Class | null = klass; c !== null; c = c.parent)
        for (const n of names) {
            const f = c.tryField(n);
            if (f && !f.isStatic) return f.offset;
        }
    return -1;
}

let iidFn: NativeFunction<number, [NativePointerValue, NativePointerValue]> | null = null;
let iidInfo: NativePointer = NULL;
let cachedPtrOff = -2;

/** UnityEngine.Object.GetInstanceID() (unique for the session, unlike raw pointers that get reused). */
export function iid(p: NativePointer): number {
    if (iidFn === null) {
        const m = cls("UnityEngine.CoreModule", "UnityEngine.Object").method("GetInstanceID", 0);
        iidFn = new NativeFunction(m.virtualAddress, "int", ["pointer", "pointer"]);
        iidInfo = m.handle;
    }
    return iidFn(p, iidInfo) as number;
}

/** true while the native Unity object behind a managed wrapper still exists (m_CachedPtr != 0). */
export function alive(p: NativePointer): boolean {
    if (p.isNull()) return false;
    if (cachedPtrOff === -2) cachedPtrOff = fieldOffset(cls("UnityEngine.CoreModule", "UnityEngine.Object"), "m_CachedPtr");
    if (cachedPtrOff < 0) return true;
    return !p.add(cachedPtrOff).readPointer().isNull();
}

/** Wrap an instance method as a cheap native call: fn(self, ...args). */
export function nativeMethod(m: Il2Cpp.Method<any>, ret: NativeFunctionReturnType, args: NativeFunctionArgumentType[]): (...a: any[]) => any {
    const f = new NativeFunction(m.virtualAddress, ret, ["pointer", ...args, "pointer"]);
    const info = m.handle;
    return (...a: any[]) => (f as any)(...a, info);
}

/** Cache class handle -> assignable-to-target answers. */
export function classChecker(target: Il2Cpp.Class): (obj: NativePointer) => boolean {
    const memo = new Map<string, boolean>();
    return (obj: NativePointer) => {
        const k = obj.readPointer();
        const key = k.toString();
        let v = memo.get(key);
        if (v === undefined) {
            try { v = target.isAssignableFrom(new Il2Cpp.Class(k)); } catch { v = false; }
            memo.set(key, v);
        }
        return v;
    };
}

export function nameOf(obj: Il2Cpp.Object): string {
    return str(obj.method<Il2Cpp.String>("get_name").invoke()) ?? "";
}

export function parentOf(component: Il2Cpp.Object): Il2Cpp.Object | null {
    const t = component.method<Il2Cpp.Object>("get_transform").invoke();
    if (t.isNull()) return null;
    const p = t.method<Il2Cpp.Object>("get_parent").invoke();
    return p.isNull() ? null : p;
}

export function findMethod<T extends Il2Cpp.Method.ReturnType>(
    klass: Il2Cpp.Class,
    name: string,
    types: string[]
): Il2Cpp.Method<T> | null {
    for (let c: Il2Cpp.Class | null = klass; c !== null; c = c.parent)
        for (const m of c.methods)
            if (
                m.name === name &&
                !m.isGeneric &&
                m.parameterCount === types.length &&
                m.parameters.every((p, i) => p.type.name === types[i])
            )
                return m as Il2Cpp.Method<T>;
    return null;
}

const componentMethods = new Map<string, Il2Cpp.Method<any>>();

export function componentMethod<T extends Il2Cpp.Method.ReturnType>(
    name: string,
    ...types: string[]
): Il2Cpp.Method<T> {
    const key = `${name}(${types.join(",")})`;
    let m = componentMethods.get(key);
    if (!m) {
        const component = cls("UnityEngine.CoreModule", "UnityEngine.Component");
        m = findMethod(component, name, types) ?? undefined;
        if (!m) throw new Error(`Component.${key} not found`);
        componentMethods.set(key, m);
    }
    return m as Il2Cpp.Method<T>;
}

export function bound<T extends Il2Cpp.Method.ReturnType>(
    method: Il2Cpp.Method<T>,
    obj: Il2Cpp.Object
): Il2Cpp.Method<T> {
    return (method as any).bind(obj);
}

export function hasComponent(component: Il2Cpp.Object, type: Il2Cpp.Class): boolean {
    return !bound(componentMethod<Il2Cpp.Object>("GetComponent", "System.Type"), component)
        .invoke(type.type.object)
        .isNull();
}

export function hasComponentInParent(component: Il2Cpp.Object, type: Il2Cpp.Class): boolean {
    const m = findMethod<Il2Cpp.Object>(
        cls("UnityEngine.CoreModule", "UnityEngine.Component"),
        "GetComponentInParent",
        ["System.Type"]
    );
    if (!m) return false;
    return !bound(m, component).invoke(type.type.object).isNull();
}
