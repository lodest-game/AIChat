# build-all.ps1
# 一键构建：冒烟测试 → 端口构建打包 → win 版发布 → shell 版发布（win/linux）→ linux 图形版发布
# 所有编译产物输出到工作区 builds/ 目录；构建环境统一使用工作区 build-env/ 目录。
# 用法: powershell -File scripts\build-all.ps1 [-SkipTests]

param([switch]$SkipTests)
$ErrorActionPreference = 'Stop'

$repo = Split-Path -Parent $MyInvocation.MyCommand.Path   # scripts
$repo = Split-Path -Parent $repo                          # 仓库根
$ws = Split-Path -Parent $repo                            # 工作区根
$be = 'E:\YourWorkspace\build-env'                            # 构建环境（不再依赖工作区内的联接）
$builds = Join-Path $ws 'builds'
$cfg = Join-Path $repo 'NuGet.Config'
$dotnet = Join-Path $be '.dotnet\dotnet.exe'

if (-not (Test-Path $dotnet)) { throw "构建环境缺失: $be\.dotnet（请先准备 build-env）" }
$env:DOTNET_ROOT = "$be\.dotnet"
$env:PATH = "$env:DOTNET_ROOT;$env:PATH"
$env:DOTNET_CLI_HOME = "$be\.dotnet_home"
$env:NUGET_PACKAGES = "$be\.nuget"
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
$env:DOTNET_NOLOGO = '1'
$env:TMP = "$be\.dotnet_tmp"; $env:TEMP = "$env:TMP"
$env:APPDATA = "$be\.fake_appdata"
$env:LOCALAPPDATA = "$be\.fake_localappdata"

function Clear-Dir([string]$path) {
    if (Test-Path $path) { Remove-Item -Recurse -Force $path }
    New-Item -ItemType Directory -Path $path -Force | Out-Null
}

"== STEP 1/5 冒烟测试 =="
if (-not $SkipTests) {
    & $dotnet run --project "$repo\src\tests\AIChat.SmokeTest\AIChat.SmokeTest.csproj" -c Release --nologo -m:1 -nodeReuse:false -p:RestoreConfigFile=$cfg
    if ($LASTEXITCODE -ne 0) { throw "冒烟测试失败" }
}

"== STEP 2/5 端口构建与打包 =="
$ports = @('LMStudioModel','DeepSeekModel','NapCatClient','SnowLumaClient','ChatQQClient','OfficialQQClient','PromptTools','RagTools','UtilityTools','WebTools','SandboxTools','QQFileTools','ImageTools','PersonaTools','QQGroupFileTools')
foreach ($p in $ports) {
    & $dotnet build "$repo\ports\$p\$p.csproj" -c Release --nologo -v q -m:1 -nodeReuse:false -p:RestoreConfigFile=$cfg
    if ($LASTEXITCODE -ne 0) { throw "端口构建失败: $p" }
}
& "$PSHOME\powershell.exe" -NoProfile -ExecutionPolicy Bypass -File "$repo\scripts\make_packages.ps1"
Clear-Dir "$builds\ports"
Copy-Item "$repo\packages\*.zip" "$builds\ports\"

"== STEP 3/5 win 版发布 =="
& $dotnet publish "$repo\win\AIChat.App\AIChat.App.csproj" -c Release -r win-x64 --self-contained true /p:PublishSingleFile=true /p:IncludeNativeLibrariesForSelfExtract=false -o "$builds\win\recommended" --nologo -v q -m:1 -nodeReuse:false -p:RestoreConfigFile=$cfg
if ($LASTEXITCODE -ne 0) { throw "win 推荐版发布失败" }
Remove-Item "$builds\win\recommended\*.pdb" -ErrorAction SilentlyContinue
& $dotnet publish "$repo\win\AIChat.App\AIChat.App.csproj" -c Release -r win-x64 --self-contained true /p:PublishSingleFile=true /p:IncludeNativeLibrariesForSelfExtract=true /p:EnableCompressionInSingleFile=true -o "$builds\win\single" --nologo -v q -m:1 -nodeReuse:false -p:RestoreConfigFile=$cfg
Remove-Item "$builds\win\single\*.pdb" -ErrorAction SilentlyContinue

"== STEP 4/5 shell 版发布（win/linux 双平台） =="
& $dotnet publish "$repo\shell\AIChat.Shell\AIChat.Shell.csproj" -c Release -r win-x64 --self-contained true /p:PublishSingleFile=true /p:IncludeNativeLibrariesForSelfExtract=false -o "$builds\shell\win-x64" --nologo -v q -m:1 -nodeReuse:false -p:RestoreConfigFile=$cfg
if ($LASTEXITCODE -ne 0) { throw "shell win-x64 发布失败" }
Remove-Item "$builds\shell\win-x64\*.pdb" -ErrorAction SilentlyContinue
& $dotnet publish "$repo\shell\AIChat.Shell\AIChat.Shell.csproj" -c Release -r linux-x64 --self-contained true /p:PublishSingleFile=true /p:IncludeNativeLibrariesForSelfExtract=false -o "$builds\shell\linux-x64" --nologo -v q -m:1 -nodeReuse:false -p:RestoreConfigFile=$cfg
if ($LASTEXITCODE -ne 0) { throw "shell linux-x64 发布失败" }
Remove-Item "$builds\shell\linux-x64\*.pdb" -ErrorAction SilentlyContinue

"== STEP 5/6 linux 图形版发布 =="
& $dotnet publish "$repo\linux\AIChat.Linux\AIChat.Linux.csproj" -c Release -r linux-x64 --self-contained true /p:PublishSingleFile=true /p:IncludeNativeLibrariesForSelfExtract=false -o "$builds\linux\linux-x64" --nologo -v q -m:1 -nodeReuse:false -p:RestoreConfigFile=$cfg
if ($LASTEXITCODE -ne 0) { throw "linux 图形版发布失败" }
Remove-Item "$builds\linux\linux-x64\*.pdb" -ErrorAction SilentlyContinue

"== STEP 6/6 AppImage 打包（可选，需要 build-env\appimage-tools） =="
$appimageScript = Join-Path $repo 'scripts\build-appimage-windows.ps1'
if (Test-Path (Join-Path $be 'appimage-tools\msys\usr\bin\mksquashfs.exe')) {
    & "$PSHOME\powershell.exe" -NoProfile -ExecutionPolicy Bypass -File $appimageScript
    if ($LASTEXITCODE -ne 0) { Write-Warning "AppImage 打包失败（不影响其它产物）" }
} else {
    Write-Warning "未找到 AppImage 工具（build-env\appimage-tools），跳过；Linux 上可运行 scripts\build-linux-appimage.sh"
}

"=== 全部构建完成，产物位于: $builds ==="
Get-ChildItem $builds | ForEach-Object { " - $($_.Name)" }
exit 0
