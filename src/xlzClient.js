// xlzClient.js —— 小栗子 C# 插件宿主客户端
// 和 mcif 一样：DLL 跑在独立进程（xlzHost.exe），这里只做事件翻译、号码映射与发送回灌。
import { spawn } from "node:child_process";
import { createInterface } from "node:readline";
import fs from "node:fs";
import path from "node:path";

const FNV_OFFSET = 0xcbf29ce484222325n;
const FNV_PRIME = 0x100000001b3n;
const MASK52 = (1n << 52n) - 1n;

export function hashToNumber(str) {
    let h = FNV_OFFSET;
    const s = String(str);
    for (let i = 0; i < s.length; i++) {
        h ^= BigInt(s.charCodeAt(i));
        h = (h * FNV_PRIME) & 0xffffffffffffffffn;
    }
    const n = h & MASK52;
    return (n < 100000000n ? n + 100000000n : n).toString();
}

export class IdMap {
    constructor(file) {
        this.file = file;
        this.fwd = new Map();
        this.rev = new Map();
        this.load();
    }

    load() {
        try {
            const raw = JSON.parse(fs.readFileSync(this.file, "utf8"));
            for (const [k, v] of Object.entries(raw.entries ?? {})) {
                this.fwd.set(k, v);
                this.rev.set(v, { scene: k.slice(0, 1) === "g" ? "group" : "private", id: k.slice(2) });
            }
        } catch {
            /* 首次运行 */
        }
    }

    save() {
        try {
            fs.mkdirSync(path.dirname(this.file), { recursive: true });
            fs.writeFileSync(this.file, JSON.stringify({ entries: Object.fromEntries(this.fwd) }, null, 2));
        } catch (e) {
            console.error("[xlz] 映射表写入失败:", e?.message ?? e);
        }
    }

    toNumber(scene, id) {
        if (id === undefined || id === null || id === "") return "0";
        const raw = String(id);
        // 数字 ID 原样透传，只有 wxid / 十六进制串这类才哈希
        if (/^-?\d+$/.test(raw)) return raw;
        const k = `${scene === "group" ? "g" : "u"}:${raw}`;
        let n = this.fwd.get(k);
        if (!n) {
            n = hashToNumber(k);
            this.fwd.set(k, n);
            this.rev.set(n, { scene, id: raw });
            this.save();
        }
        return n;
    }

    toTarget(number, scene = "") {
        const raw = String(number);
        const hit = this.rev.get(raw);
        if (hit) return hit.scene === "group" ? { groupId: hit.id } : { userId: hit.id };
        // 数字 ID 没有反查表时，按调用场景直接当原号码使用
        if (/^-?\d+$/.test(raw)) {
            if (scene === "group") return { groupId: raw };
            if (scene === "private") return { userId: raw };
        }
        return null;
    }
}

export function segmentsToText(segs) {
    if (typeof segs === "string") return segs;
    const list = Array.isArray(segs) ? segs : [];
    let out = "";
    for (const seg of list) {
        const type = String(seg?.type ?? "");
        const d = seg?.data ?? {};
        switch (type) {
            case "text":
                out += String(d.text ?? "");
                break;
            case "at":
                out += `[CQ:at,qq=${d.qq ?? ""}]`;
                break;
            case "image":
                out += `[CQ:image,file=${d.file ?? d.url ?? ""}]`;
                break;
            case "face":
                out += `[CQ:face,id=${d.id ?? ""}]`;
                break;
            case "record":
                out += `[CQ:record,file=${d.file ?? ""}]`;
                break;
            case "reply":
                break;
            case "dice":
            case "rps":
            case "poke":
                out += `[CQ:${type}]`;
                break;
            default:
                break;
        }
    }
    return out;
}

export function textToSegments(text, idmap) {
    const s = String(text ?? "");
    const segs = [];
    const re = /\[CQ:(at|image|face|record),([^\]]*)\]/g;
    let last = 0;
    let m;
    while ((m = re.exec(s))) {
        if (m.index > last) segs.push({ type: "text", data: { text: s.slice(last, m.index) } });
        const kv = Object.fromEntries(
            m[2].split(",").map((x) => {
                const i = x.indexOf("=");
                return [x.slice(0, i), x.slice(i + 1)];
            }),
        );
        if (m[1] === "at") {
            const hit = idmap.toTarget(kv.qq, "private");
            if (hit?.userId) segs.push({ type: "at", data: { qq: hit.userId } });
            else segs.push({ type: "text", data: { text: "@" + (kv.qq ?? "") } });
        } else if (m[1] === "image") {
            segs.push({ type: "image", data: { file: kv.file ?? "", url: kv.file ?? "" } });
        } else if (m[1] === "face") {
            segs.push({ type: "face", data: { id: kv.id ?? "" } });
        } else {
            segs.push({ type: "record", data: { file: kv.file ?? "" } });
        }
        last = m.index + m[0].length;
    }
    if (last < s.length) segs.push({ type: "text", data: { text: s.slice(last) } });
    if (segs.length === 0) segs.push({ type: "text", data: { text: s } });
    return segs;
}

export class XlzHost {
    constructor(opts) {
        this.botId = opts.botId;
        this.dll = opts.dll;
        this.exe = opts.exe;
        this.runtimeDir = opts.runtimeDir;
        this.selfId = String(opts.selfId ?? "");
        this.qq = String(opts.qq ?? "");
        this.onSend = opts.onSend ?? (() => {});
        this.onLog = opts.onLog ?? (() => {});
        this.proc = null;
        this.ready = false;
        this.chain = Promise.resolve();
        this.idmap = new IdMap(path.join(this.runtimeDir, "state.json"));
    }

    prepare() {
        fs.mkdirSync(this.runtimeDir, { recursive: true });
        if (!this.qq || this.qq.startsWith("hash:")) {
            this.qq = /^\d+$/.test(this.selfId) ? this.selfId : hashToNumber("bot:" + this.botId);
        }
    }

    async start() {
        this.prepare();
        this.proc = spawn(this.exe, ["--plugin", this.dll, "--qq", this.qq, "--data", this.runtimeDir], {
            cwd: this.runtimeDir,
            stdio: ["pipe", "pipe", "pipe"],
            windowsHide: true,
        });
        const rl = createInterface({ input: this.proc.stdout });
        rl.on("line", (line) => this._onLine(line));
        this.proc.stderr.on("data", (buf) => {
            const t = buf.toString().trim();
            if (t) this.onLog("stderr: " + t);
        });
        this.proc.on("exit", (code) => {
            this.ready = false;
            this.onLog(`宿主进程退出 code=${code}`);
        });
        await new Promise((resolve, reject) => {
            const timer = setTimeout(() => reject(new Error(`[xlz] ${this.botId} 宿主 15s 未就绪`)), 15000);
            this._onReady = () => {
                clearTimeout(timer);
                resolve();
            };
        });
    }

    _onLine(line) {
        let msg;
        try {
            msg = JSON.parse(line);
        } catch {
            return;
        }
        switch (msg.type) {
            case "ready":
                this.ready = true;
                this.plugin = { name: msg.name, desc: msg.desc };
                this._onReady?.();
                break;
            case "log":
                this.onLog(msg.msg);
                break;
            case "send_group":
                this.onSend({ scene: "group", number: msg.group, text: msg.msg });
                break;
            case "send_private":
                this.onSend({ scene: "private", number: msg.user, text: msg.msg });
                break;
            case "send_temp":
                this.onSend({ scene: "private", number: msg.user, group: msg.group, text: msg.msg });
                break;
            default:
                break;
        }
    }

    push(kind, payload) {
        if (!this.proc || this.proc.killed) return Promise.resolve();
        const line = JSON.stringify({ cmd: kind, ...payload });
        this.chain = this.chain.then(
            () =>
                new Promise((resolve) => {
                    this.proc.stdin.write(line + "\n", () => resolve());
                }),
        );
        return this.chain;
    }

    async stop() {
        if (!this.proc || this.proc.killed) return;
        try {
            this.proc.stdin.write('{"cmd":"exit"}\n');
        } catch {
            /* ignore */
        }
        const p = this.proc;
        this.proc = null;
        await new Promise((resolve) => {
            const t = setTimeout(() => {
                try {
                    p.kill();
                } catch {
                    /* ignore */
                }
                resolve();
            }, 3000);
            p.on("exit", () => {
                clearTimeout(t);
                resolve();
            });
        });
    }
}
