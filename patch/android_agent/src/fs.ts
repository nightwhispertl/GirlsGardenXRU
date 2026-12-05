// Minimal Android arm64 bionic libc file helpers for Frida Gadget.

const libc = Process.getModuleByName("libc.so");
const fn = (name: string, ret: NativeFunctionReturnType, args: NativeFunctionArgumentType[]): any =>
    new NativeFunction(libc.getExportByName(name), ret, args);

const opendir = fn("opendir", "pointer", ["pointer"]);
const readdir = fn("readdir", "pointer", ["pointer"]);
const closedir = fn("closedir", "int", ["pointer"]);
const mkdir = fn("mkdir", "int", ["pointer", "int"]);
const rename = fn("rename", "int", ["pointer", "pointer"]);
const unlink = fn("unlink", "int", ["pointer"]);
const stat = fn("stat", "int", ["pointer", "pointer"]);

const DIRENT_TYPE = 18;
const DIRENT_NAME = 19;
const DT_REG = 8;
const STAT_SIZE = 48;
const STAT_MTIME = 88;

export function listFiles(dir: string): string[] {
    const d = opendir(Memory.allocUtf8String(dir)) as NativePointer;
    if (d.isNull()) return [];
    const names: string[] = [];
    try {
        for (; ;) {
            const e = readdir(d) as NativePointer;
            if (e.isNull()) break;
            if (e.add(DIRENT_TYPE).readU8() === DT_REG)
                names.push(e.add(DIRENT_NAME).readUtf8String()!);
        }
    } finally {
        closedir(d);
    }
    return names;
}

export function mkdirs(dir: string): void {
    let path = "";
    for (const part of dir.split("/")) {
        if (part === "") continue;
        path += "/" + part;
        mkdir(Memory.allocUtf8String(path), 0o770);
    }
}

export function move(from: string, to: string): void {
    if ((rename(Memory.allocUtf8String(from), Memory.allocUtf8String(to)) as number) !== 0)
        throw new Error(`rename ${from} -> ${to} failed`);
}

export function remove(path: string): void {
    unlink(Memory.allocUtf8String(path));
}

export function statFile(path: string): { size: number; mtime: number } | null {
    const buf = Memory.alloc(256);
    if ((stat(Memory.allocUtf8String(path), buf) as number) !== 0) return null;
    return {
        size: buf.add(STAT_SIZE).readS64().toNumber(),
        mtime: buf.add(STAT_MTIME).readS64().toNumber() * 1000 +
            Math.floor(buf.add(STAT_MTIME + 8).readS64().toNumber() / 1e6),
    };
}

export const exists = (path: string): boolean => statFile(path) !== null;

export function readAllBytes(path: string): Uint8Array {
    return new Uint8Array(File.readAllBytes(path));
}

export function writeAllBytes(path: string, data: Uint8Array): void {
    const buf = data.buffer.slice(data.byteOffset, data.byteOffset + data.byteLength) as ArrayBuffer;
    File.writeAllBytes(path, buf);
}

export function copyFileIfNeeded(src: string, dst: string): boolean {
    const s = statFile(src);
    if (!s) return false;
    const d = statFile(dst);
    if (d && d.size === s.size) return true;
    writeAllBytes(dst, readAllBytes(src));
    return true;
}

/** Find native lib dir containing libggxru.so (called at top-level before Il2Cpp main thread). */
export function libDir(): string {
    const dirOf = (p: string) => p.substring(0, p.lastIndexOf("/"));
    const mod = Process.findModuleByName("libggxru.so");
    if (mod !== null) return dirOf(mod.path);
    for (const rawLine of File.readAllText("/proc/self/maps").split("\n")) {
        const line = rawLine.trim();
        const i = line.indexOf("/");
        if (i >= 0 && line.endsWith("/libggxru.so"))
            return dirOf(line.substring(i));
    }
    throw new Error("cannot locate libggxru.so in /proc/self/maps");
}
