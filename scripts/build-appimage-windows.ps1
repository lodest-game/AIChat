# build-appimage-windows.ps1
# 在 Windows 上直接构建 Linux AppImage（无需 Linux 机器）：
#   - 使用 build-env/appimage-tools 下的 AppImage type-2 运行时 + MSYS2 版 mksquashfs；
#   - 前置：先运行 build-all.ps1 产出 builds/linux/linux-x64 发布物；
#   - MSYS2 运行时需要创建命名管道，本脚本需在完全权限下执行。
# 产物：builds/linux/AIChat-x86_64.AppImage（单文件，Linux Mint 等发行版直接运行）

$ErrorActionPreference = 'Stop'
$repo = Split-Path -Parent $MyInvocation.MyCommand.Path
$repo = Split-Path -Parent $repo
$ws = Split-Path -Parent $repo
# v2 目录结构：工具链仍位于工作区根 build-env（与 v1 共用），产物输出到 v2/builds
$tools = 'E:\YourWorkspace\build-env\appimage-tools'
$builds = Join-Path $ws 'builds\linux'
$publish = Join-Path $builds 'linux-x64'
$appdir = Join-Path $builds 'AIChat.AppDir'
$msysBin = Join-Path $tools 'msys\usr\bin'
$runtime = Join-Path $tools 'runtime-x86_64'

if (-not (Test-Path "$msysBin\mksquashfs.exe")) { throw "缺少 build-env\appimage-tools\msys（请先下载 MSYS2 squashfs 工具）" }
if (-not (Test-Path $runtime)) { throw "缺少 AppImage 运行时 runtime-x86_64" }
if (-not (Test-Path "$publish\aichat-gui")) { throw "缺少 linux 发布物，请先运行 build-all.ps1" }

"== 组装 AppDir =="
if (Test-Path $appdir) { Remove-Item -Recurse -Force $appdir }
New-Item -ItemType Directory -Path "$appdir\usr\bin" -Force | Out-Null
New-Item -ItemType Directory -Path "$appdir\usr\share\applications" -Force | Out-Null
New-Item -ItemType Directory -Path "$appdir\usr\share\icons\hicolor\256x256\apps" -Force | Out-Null

# 主程序改名 .exe：MSYS 权限模拟会为 .exe 标可执行；Linux 内核按 ELF 魔数运行，不介意扩展名
Copy-Item "$publish\aichat-gui" "$appdir\usr\bin\aichat-gui.exe"
foreach ($f in Get-ChildItem $publish -File | Where-Object { $_.Name -ne 'aichat-gui' }) {
    Copy-Item $f.FullName "$appdir\usr\bin\$($f.Name)"
}

# AppRun（带 shebang 自动 0755）
# 数据目录策略：优先 AppImage 所在目录（与 Windows 版一致，程序旁生成 ports/ 与 data/）；
# 目录不可写时回退用户目录 ~/.local/share/aichat
# 注意：必须无 BOM 的纯 ASCII shebang，否则 MSYS 权限模拟不会标记可执行（曾导致 execv Permission denied）
$apprun = @'
#!/bin/sh
HERE="$(dirname "$(readlink -f "$0")")"
export LD_LIBRARY_PATH="$HERE/usr/bin:${LD_LIBRARY_PATH:-}"
if [ -n "${APPIMAGE:-}" ] && [ -w "$(dirname "$APPIMAGE")" ]; then
    export AICHAT_HOME="$(dirname "$APPIMAGE")"
elif [ -z "${AICHAT_HOME:-}" ]; then
    export AICHAT_HOME="$HOME/.local/share/aichat"
fi
exec "$HERE/usr/bin/aichat-gui.exe" "$@"
'@.TrimStart("`r", "`n")
[System.IO.File]::WriteAllText("$appdir\AppRun", $apprun, [System.Text.Encoding]::ASCII)

$desktop = @'
[Desktop Entry]
Name=AIChat
Comment=AIChat cross-platform agent host (Linux GUI)
Exec=AppRun
Icon=aichat
Type=Application
Categories=Utility;
'@.TrimStart("`r", "`n")
[System.IO.File]::WriteAllText("$appdir\aichat.desktop", $desktop, [System.Text.Encoding]::ASCII)
Copy-Item "$appdir\aichat.desktop" "$appdir\usr\share\applications\aichat.desktop"
Copy-Item "$repo\assets\AI.png" "$appdir\usr\share\icons\hicolor\256x256\apps\aichat.png"
Copy-Item "$repo\assets\AI.png" "$appdir\.DirIcon"

"== 生成 SquashFS =="
$squashfs = Join-Path $builds 'aichat.squashfs'
if (Test-Path $squashfs) { Remove-Item $squashfs -Force }
& "$msysBin\mksquashfs.exe" $appdir $squashfs -noappend -no-progress -comp zstd 2>&1 | Select-Object -Last 2
if ($LASTEXITCODE -ne 0 -or -not (Test-Path $squashfs)) { throw "mksquashfs 失败" }

# 自检：AppRun 必须带可执行位（曾因 BOM 破坏 shebang 导致 Linux 上 execv Permission denied）
$check = (& "$msysBin\unsquashfs.exe" -ll $squashfs 2>&1 | Select-String 'AppRun').ToString()
if ($check -notmatch 'rwxr-xr-x') {
    throw "AppRun 权限自检失败: $check（请确认脚本无 BOM 且以 ASCII 写入）"
}
"AppRun 权限自检通过: $($check.Trim())"

"== 拼接运行时 =="
$appimage = Join-Path $builds 'AIChat-x86_64.AppImage'
if (Test-Path $appimage) { Remove-Item $appimage -Force }
$fs = [System.IO.File]::Open($appimage, [System.IO.FileMode]::CreateNew)
try {
    $rb = [System.IO.File]::ReadAllBytes($runtime)
    $fs.Write($rb, 0, $rb.Length)
    $sb = [System.IO.File]::ReadAllBytes($squashfs)
    $fs.Write($sb, 0, $sb.Length)
}
finally { $fs.Dispose() }
Remove-Item $squashfs -Force
Remove-Item $appdir -Recurse -Force

"=== AppImage 已生成: $appimage ==="
$size = [math]::Round((Get-Item $appimage).Length / 1MB, 1)
"大小: $size MB（Linux 上 chmod +x 后即可运行）"
exit 0
