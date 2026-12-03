# VanBot.Bridge.XLZ

把小栗子（xlz）C# 插件接到 [VanBot.Core](https://github.com/Van-Zone/VanBot.Core) 的宿主。

仓库里只有桥：一个 32 位宿主程序的源码、stdio 协议客户端、单文件桥插件。小栗子的 `SDK.dll`、Unity、Newtonsoft、以及任何插件 DLL 都不在本仓库内。

## 链路

```
VanBot.Core 事件 ──JSON/stdio──▶ xlzHost.exe ──反射──▶ 插件 .dll
VanBot.Core 发送 ◀──JSON/stdio── xlzHost.exe ◀── 插件 API 调用
```

## 目录

```
src/XlzHost.cs       宿主主程序：反射加载程序集、调 apprun、建 API 表、事件分发
src/xlzClient.js     宿主客户端：起进程、逐行 JSON、号码映射、消息段转换
plugin/xlz_host.js   打包好的桥插件，放进 app/plugin/ts/
build.ps1            编译出 build/xlzHost.exe
```

## 插件要求

按小栗子 C# SDK 写的插件即可：类实现 `IRecvicetPrivateMessage` / `IGroupMessage` 等接口，`RobotCore.AppRun.apprun(string apidata, string pluginkey)` 返回插件信息与回调地址。宿主用反射加载程序集并调用 `apprun`，不需要 `DllExport`。

回调已接：私聊、群聊、启用、禁用。事件回调（`EventcallBack`）尚未接。

## 已实现的 API

- 输出日志
- 发送好友消息 / 发送群消息 / 发送群临时消息
- 取插件数据目录 / 取框架 QQ
- 取昵称_从缓存 / 强制取昵称 / 取群名片 / 取群名称_从缓存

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

## 装进框架

```
app/bridge/xlz/xlzHost.exe      build 出来的宿主
app/bridge/xlz/*.dll            SDK / Unity / Newtonsoft（自备）
app/plugin/xlz/*.dll            小栗子插件（自备）
app/plugin/ts/xlz_host.js       桥插件，同目录还需 xlz_host/xlzClient.js
```

每个账号在自己的数据目录里跑一份宿主，插件数据与 `state.json` 互不覆盖。

## 范围

不含、也不会包含：小栗子 SDK 与运行库、任何插件 DLL、插件数据。这些属于第三方，各自的授权与分发条件请自行确认并遵守。仓库提供的只是让它们跑在这个框架里的适配层。

许可：[AGPL-3.0](LICENSE)。
