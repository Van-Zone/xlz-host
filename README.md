# xlz-host

小栗子（xlz）C# 插件的独立宿主。反射加载插件程序集、调 `apprun`、把机器人事件送进插件回调，把插件调用的 API 回吐成 JSON 行。

C# / .NET Framework 4 编出来的 32 位单文件程序，不依赖任何机器人框架：任何能起子进程、能读写管道的东西都能接它。

## 链路

```
调用方 ──JSON/stdio──▶ xlzHost.exe ──反射──▶ 插件 .dll
调用方 ◀──JSON/stdio── xlzHost.exe ◀── 插件 API 调用
```

## 目录

```
src/XlzHost.cs       宿主主程序：反射加载程序集、调 apprun、建 API 表、事件分发
src/xlzClient.js     宿主客户端：起进程、逐行 JSON、号码映射、消息段转换（协议以此为准）
plugin/xlz_host.js   可选的桥插件：把它接到 VanBot.Core 用；不用 Core 直接删
build.ps1            编译出 build/xlzHost.exe
```

`src/xlzClient.js` 是这套 stdio 协议的参考实现。要接到别的框架上，照它的读写顺序抄一遍即可，宿主不用改。

## 插件要求

按小栗子 C# SDK 写的插件即可：类实现 `IRecvicetPrivateMessage` / `IGroupMessage` 等接口，`RobotCore.AppRun.apprun(string apidata, string pluginkey)` 返回插件信息与回调地址。宿主用反射加载程序集并调用 `apprun`，不需要 `DllExport`。

回调已接：私聊、群聊、启用、禁用。事件回调（`EventcallBack`）尚未接。

## 已实现的 API

- 输出日志
- 发送好友消息 / 发送群消息 / 发送群临时消息
- 取插件数据目录 / 取框架 QQ
- 取昵称_从缓存 / 强制取昵称 / 取群名片 / 取群名称_从缓存

取名字的四个接口有地址，但目前固定返回空串：宿主不持有好友备注和群名片，返回空串比编一个名字更安全，插件应自行降级为号码。

其余 API 不提供地址，插件调用时拿不到函数指针，会自己走失败分支。要补就在 `src/XlzHost.cs` 的 `BuildApiTable()` 里加委托和表项。

## 编译

```
.\build.ps1
```

编译期只要 `Newtonsoft.Json.dll`，其余运行库由 `XlzHost.cs` 在运行时从宿主同目录预加载。默认从 `lib\` 取，也可以指别处：

```
.\build.ps1 -LibDir "D:\xlz\lib"
```

必须 `/platform:x86`：插件是 32 位程序集，位数不对时反射加载会直接失败。

`XlzHost.exe.config` 要和 exe 放一起——它开着 `loadFromRemoteSources`，否则从网上下来的插件程序集加载不起来。

## 接到 VanBot.Core（可选）

`plugin/xlz_host.js` 是把宿主接进框架的桥，连同 `src/xlzClient.js` 一起放进去：

```
app/bridge/xlz/xlzHost.exe      build 出来的宿主
app/bridge/xlz/*.dll            SDK / Unity / Newtonsoft（自备）
app/plugin/xlz/*.dll            小栗子插件（自备）
app/plugin/ts/xlz_host.js       桥插件
app/plugin/ts/xlz_host/         xlzClient.js
```

每个账号在自己的数据目录里跑一份宿主，插件数据与 `state.json` 互不覆盖。不用 VanBot.Core 的话这一节整段忽略，`plugin/` 可以删。

## 参考

小栗子的 SDK 与文档不公开，没有可引用的仓库。插件接口按官方 SDK 的程序集与示例插件对齐：类实现 `IRecvicetPrivateMessage` / `IGroupMessage` 等接口，入口是 `RobotCore.AppRun.apprun`。SDK 本身不随本仓库分发。

## 范围

不含、也不会包含：小栗子 SDK 与运行库、任何插件 DLL、插件数据。这些属于第三方，各自的授权与分发条件请自行确认并遵守。这里提供的只是让它们跑在框架之外的适配层。

许可：[AGPL-3.0](LICENSE)。
