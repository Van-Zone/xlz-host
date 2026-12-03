//
// xlz_host —— 把小栗子（xlz）C# 插件接到 VanBot.Core 的插件桥
//
// 隔离模型：
//   框架(本插件) ──stdio JSON──▶ xlzHost.exe(32位独立进程) ──▶ 目标 .dll
//
// 目录约定（全部相对框架根 app）：
//   bridge/xlz/           宿主程序与 SDK 运行库（只放桥，不放插件/账号数据）
//   xlz/                  插件数据直接放这里，不再套 botId
//   plugin/xlz/*.dll      小栗子插件
//   plugin/ts/xlz_host    本插件与宿主客户端
//
// 不需要配置文件：框架里启用的每个账号，自动挂载 plugin/xlz 下全部 DLL。
//
import fs from "node:fs";
import path from "node:path";
import { fileURLToPath } from "url";
import { definePlugin } from "../../src/core/pluginContext.js";
import { XlzHost, segmentsToText, textToSegments } from "./xlz_host/xlzClient.js";

const HERE = path.dirname(fileURLToPath(import.meta.url)); // app/plugin/ts
const APP_ROOT = path.resolve(HERE, "..", ".."); // 框架根 app
const FW_ROOT = APP_ROOT; // 框架目录
const XLZ_HOME = path.join(APP_ROOT, "bridge", "xlz");
const XLZ_DATA = APP_ROOT;
const DLL_DIR = path.join(APP_ROOT, "plugin", "xlz");
const HOST_EXE = path.join(XLZ_HOME, "xlzHost.exe");

function readFrameworkBots() {
    try {
        const raw = JSON.parse(fs.readFileSync(path.join(FW_ROOT, "config.json"), "utf8"));
        return (raw?.bots ?? []).filter((b) => b?.botId && b.enable !== false);
    } catch {
        return [];
    }
}

function discoverPlugins() {
    try {
        return fs
            .readdirSync(DLL_DIR)
            .filter((f) => /\.dll$/i.test(f))
            .map((f) => ({ name: path.basename(f, path.extname(f)), dll: path.join(DLL_DIR, f) }));
    } catch {
        return [];
    }
}

function buildEntries() {
    const bots = readFrameworkBots();
    const plugins = discoverPlugins();
    const entries = [];
    for (const b of bots) {
        const botId = String(b.botId);
        const multi = plugins.length > 1;
        for (const p of plugins) {
            entries.push({
                botId,
                qq: b.qq ?? b.uin ?? "",
                dll: p.dll,
                plugin: p.name,
                runtimeDir: multi ? path.join(XLZ_DATA, p.name) : XLZ_DATA,
                key: `${botId}#${p.name}`,
                enabled: true,
            });
        }
    }
    return entries;
}

export default definePlugin(
    {
        name: "xlz_host",
        version: "0.1.0",
        description: "把小栗子(xlz)C#插件接入VanBot：插件跑在独立进程，桥只做事件翻译与发送回灌",
        requiresCapabilities: ["text"],
        permissions: ["user"],
    },
    (ctx) => {
        const hosts = new Map();
        const bots = new Map();
        const caps = new Map();
        let entries = [];

        function tag(entry, multi) {
            return multi ? `${entry.botId}:${entry.plugin}` : entry.botId;
        }

        async function startHost(entry, selfId, multi) {
            const t = tag(entry, multi);
            if (!fs.existsSync(HOST_EXE)) throw new Error("缺少宿主程序 " + HOST_EXE);
            const h = new XlzHost({
                botId: entry.botId,
                qq: entry.qq,
                selfId,
                dll: entry.dll,
                exe: HOST_EXE,
                runtimeDir: entry.runtimeDir,
                onLog: (m) => console.log(`[xlz:${t}] ${m}`),
                onSend: async ({ scene, number, text }) => {
                    try {
                        const bot = bots.get(entry.botId);
                        if (!bot) return console.warn(`[xlz:${t}] 还没有事件，无法确定要发往哪个 bot`);
                        const target = h.idmap.toTarget(number, scene);
                        if (!target) {
                            console.warn(`[xlz:${t}] 插件要发往未知号码 ${number}，已丢弃`);
                            return;
                        }
                        const key = target.groupId ? `g:${target.groupId}` : `u:${target.userId}`;
                        await bot.sendMsg(target, textToSegments(text, h.idmap), { capabilities: caps.get(key) });
                    } catch (e) {
                        console.error(`[xlz:${t}] 发送失败:`, e?.message ?? e);
                    }
                },
            });
            await h.start();
            console.log(`[xlz:${t}] 插件已就绪: ${h.plugin?.name ?? "?"} ｜框架号 ${h.qq}`);
            hosts.set(entry.key, h);
            return h;
        }

        async function pushTo(h, entry, event, multi) {
            const t = tag(entry, multi);
            const msg = segmentsToText(event.message);
            if (event.groupId) {
                const g = h.idmap.toNumber("group", event.groupId);
                const u = h.idmap.toNumber("private", event.userId);
                console.log(`[xlz:${t}] 群 ${g}（${event.groupId}）｜用户 ${u}（${event.userId}）`);
                await h.push("group", {
                    group: g,
                    user: u,
                    msg,
                    card: String(event.raw?.sender?.card ?? event.raw?.sender?.name ?? ""),
                    groupname: String(event.raw?.group_name ?? event.raw?.groupName ?? ""),
                    random: String((event.raw?.message_id ?? event.time ?? 0) >>> 0),
                    req: 0,
                    mtype: 134,
                });
            } else {
                const u = h.idmap.toNumber("private", event.userId);
                console.log(`[xlz:${t}] 私聊 用户 ${u}（${event.userId}）`);
                await h.push("private", {
                    user: u,
                    msg,
                    card: String(event.raw?.sender?.card ?? event.raw?.sender?.name ?? ""),
                    random: String((event.raw?.message_id ?? event.time ?? 0) >>> 0),
                    req: 0,
                    mtype: 166,
                });
            }
        }

        return {
            async onEnable() {
                entries = buildEntries();
            },

            async onEvent(event, bot) {
                if (!event?.botId) return;
                if (event.postType !== "group_message" && event.postType !== "private_message") return;

                const list = entries.filter((e) => e.botId === event.botId && e.enabled);
                if (!list.length) return;
                const multi = list.length > 1;

                bots.set(event.botId, bot);

                for (const entry of list) {
                    if (!entry.dll || !fs.existsSync(entry.dll)) continue;
                    if (hosts.has(entry.key)) continue;
                    try {
                        await startHost(entry, event.selfId, multi);
                    } catch (e) {
                        console.error(`[xlz_host] ${entry.key} 启动失败:`, e?.message ?? e);
                    }
                }

                const key = event.groupId ? `g:${event.groupId}` : `u:${event.userId}`;
                if (event.capabilities) caps.set(key, event.capabilities);

                for (const entry of list) {
                    const h = hosts.get(entry.key);
                    if (!h) continue;
                    try {
                        await pushTo(h, entry, event, multi);
                    } catch (e) {
                        console.error(`[xlz:${tag(entry, multi)}] 转发失败:`, e?.message ?? e);
                    }
                }
            },

            async onDisable() {
                for (const h of hosts.values()) await h.stop();
                hosts.clear();
                bots.clear();
                caps.clear();
            },
        };
    },
);


