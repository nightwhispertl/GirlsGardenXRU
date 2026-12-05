// File + Android logcat logger (Android/data/<pkg>/files/ggxru/log.txt + tag GGXRU).

let logFile: File | null = null;
let androidLog: NativeFunction<number, [number, NativePointerValue, NativePointerValue]> | null = null;
let logTag: NativePointer | null = null;

try {
    const liblog = Process.findModuleByName("liblog.so");
    if (liblog) {
        androidLog = new NativeFunction(liblog.getExportByName("__android_log_write"), "int", ["int", "pointer", "pointer"]);
        logTag = Memory.allocUtf8String("GGXRU");
    }
} catch { }

export function openLogFile(path: string): void {
    try {
        logFile = new File(path, "w");
    } catch {
        logFile = null;
    }
}

function write(level: string, prio: number, msg: string): void {
    const line = `[${new Date().toISOString().substring(11, 23)}] [${level}] ${msg}`;
    if (androidLog && logTag) {
        try { androidLog(prio, logTag, Memory.allocUtf8String(line)); } catch { }
    }
    try { console.log(`[GGXRU] ${line}`); } catch { }
    if (logFile !== null) {
        try {
            logFile.write(line + "\n");
            logFile.flush();
        } catch { }
    }
}

export const info = (m: string): void => write("INFO", 4, m);
export const warn = (m: string): void => write("WARN", 5, m);
export const error = (m: string): void => write("ERROR", 6, m);
export const errorOf = (where: string, e: unknown): void => {
    const detail = e instanceof Error ? (e.stack ?? e.message) : String(e);
    write("ERROR", 6, `${where}: ${detail}`);
};
