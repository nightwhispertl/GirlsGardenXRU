// GC handles that work on Unity 6: il2cpp_gchandle_* switched to pointer-sized handles there,
// while frida-il2cpp-bridge 0.14 still declares them as uint32 (target() then returns null).
// We detect the right ABI once by round-tripping an object, and fall back to plain pointers.
import * as log from "./log.js";

type Mode = "ptr" | "u32" | "none";
let mode: Mode | null = null;
let fNew: NativeFunction<any, any> | null = null;
let fGet: NativeFunction<any, any> | null = null;
let fFree: NativeFunction<any, any> | null = null;

function exp(name: string): NativePointer {
    const p = Il2Cpp.module.findExportByName(name);
    if (!p) throw new Error(name + " not exported");
    return p;
}

function detect(sample: NativePointer): Mode {
    try {
        const nP = new NativeFunction(exp("il2cpp_gchandle_new"), "pointer", ["pointer", "bool"]);
        const gP = new NativeFunction(exp("il2cpp_gchandle_get_target"), "pointer", ["pointer"]);
        const frP = new NativeFunction(exp("il2cpp_gchandle_free"), "void", ["pointer"]);
        const h = nP(sample, 0) as NativePointer;
        const t = gP(h) as NativePointer;
        if (t.equals(sample)) { fNew = nP; fGet = gP; fFree = frP; frP(h); log.info("gc: pointer-sized handles"); return "ptr"; }
        frP(h);
        const nU = new NativeFunction(exp("il2cpp_gchandle_new"), "uint32", ["pointer", "bool"]);
        const gU = new NativeFunction(exp("il2cpp_gchandle_get_target"), "pointer", ["uint32"]);
        const frU = new NativeFunction(exp("il2cpp_gchandle_free"), "void", ["uint32"]);
        const h2 = nU(sample, 0) as number;
        const t2 = gU(h2) as NativePointer;
        if (t2.equals(sample)) { fNew = nU; fGet = gU; fFree = frU; frU(h2); log.info("gc: uint32 handles"); return "u32"; }
        frU(h2);
    } catch (e) { log.errorOf("gc detect", e); }
    log.warn("gc: handles unusable, holding raw pointers");
    return "none";
}

export class Handle {
    private constructor(private readonly h: any, private readonly raw: NativePointer) { }

    static of(obj: Il2Cpp.Object | NativePointer): Handle {
        const p = obj instanceof NativePointer ? obj : (obj as Il2Cpp.Object).handle;
        if (mode === null) mode = detect(p);
        if (mode === "none" || !fNew) return new Handle(null, p);
        return new Handle(fNew(p, 0), p);
    }

    get target(): Il2Cpp.Object | null {
        if (mode === "none" || this.h === null || !fGet) return this.raw.isNull() ? null : new Il2Cpp.Object(this.raw);
        const t = fGet(this.h) as NativePointer;
        return t.isNull() ? null : new Il2Cpp.Object(t);
    }

    free(): void {
        if (this.h !== null && fFree) { try { fFree(this.h); } catch { } }
    }
}
