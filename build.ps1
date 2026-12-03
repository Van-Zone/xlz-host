# 编译 32 位宿主。小栗子插件是 32 位程序集，宿主必须同为 x86。
#
# 仓库不含任何第三方运行库：Newtonsoft.Json.dll、SDK.dll、Unity 相关 dll
# 都要自己放进 lib\（或用 -LibDir 指到别处）。编译期只需要 Newtonsoft，
# 其余由 XlzHost.cs 在运行时从同目录预加载。
#
# 用法：
#   .\build.ps1
#   .\build.ps1 -LibDir "D:\xlz\lib"
param(
    [string]$LibDir = ""
)

$ErrorActionPreference = "Stop"

$here = Split-Path -Parent $MyInvocation.MyCommand.Path
if ([string]::IsNullOrWhiteSpace($LibDir)) { $LibDir = Join-Path $here "lib" }

$csc = "C:\Windows\Microsoft.NET\Framework\v4.0.30319\csc.exe"
if (-not (Test-Path $csc)) { throw "找不到 .NET Framework 4 的 csc.exe" }
if (-not (Test-Path (Join-Path $LibDir "Newtonsoft.Json.dll"))) {
    throw "缺少 $(Join-Path $LibDir 'Newtonsoft.Json.dll')，请把运行库放进 lib\ 或用 -LibDir 指定"
}

New-Item -ItemType Directory "$here\build" -Force | Out-Null
& $csc /nologo /target:exe /platform:x86 /utf8output /out:"$here\build\xlzHost.exe" `
    /r:"$(Join-Path $LibDir 'Newtonsoft.Json.dll')" "$here\src\XlzHost.cs"
if ($LASTEXITCODE -ne 0) { throw "xlzHost 编译失败" }

Write-Output "ok: $here\build\xlzHost.exe"
