# make_packages.ps1
# 打包官方端口补充包：把已编译的端口 dll 打成 zip，供用户下载后放入 ports/ 目录。
# 注意：zip 内只含端口 dll，绝不包含 AIChat.Core.dll（宿主已内置）。

$ErrorActionPreference = 'Stop'
# 脚本位于仓库 scripts/ 子目录，仓库根为上一级（兼容不同调用方式下 MyCommand.Path 为空的场景）
$root = if ($MyInvocation.MyCommand.Path) {
    Split-Path -Parent (Split-Path -Parent $MyInvocation.MyCommand.Path)
} else {
    Split-Path -Parent $PSScriptRoot
}
$packages = Join-Path $root 'packages'
if (Test-Path $packages) { Remove-Item -Recurse -Force $packages }
New-Item -ItemType Directory -Path $packages | Out-Null

Add-Type -AssemblyName System.IO.Compression.FileSystem

function Pack-Port {
    param([string]$ProjectDir, [string]$ZipName)
    # 优先取默认 net8.0 输出（最新构建）；win-x64 是历史 RID 构建残留（可能含旧 dll），仅作兜底
    $binDir = Join-Path $ProjectDir "bin\Release\net8.0"
    if (-not (Test-Path (Join-Path $binDir '*.dll'))) { $binDir = Join-Path $ProjectDir "bin\Release\net8.0\win-x64" }
    $files = Get-ChildItem -Path $binDir -Filter *.dll -ErrorAction SilentlyContinue | Where-Object { $_.Name -ne 'AIChat.Core.dll' }
    if ($files.Count -eq 0) { throw "未找到 $ProjectDir 的端口 dll，请先 dotnet build" }

    $stage = Join-Path $env:TEMP ("port_" + [guid]::NewGuid().ToString('N'))
    New-Item -ItemType Directory -Path $stage | Out-Null
    foreach ($f in $files) { Copy-Item $f.FullName (Join-Path $stage $f.Name) }

    # 端口配置说明 schema（随包分发：设置页中文说明由端口包自供，主程序零绑定）
    # 注意：旧 RID 输出目录（win-x64）可能没有 schema，兜底从默认 net8.0 输出补取
    $plainDir = Join-Path $ProjectDir "bin\Release\net8.0"
    $schemaFiles = @(Get-ChildItem -Path $binDir -Filter *.schema.json -ErrorAction SilentlyContinue)
    if ($schemaFiles.Count -eq 0 -and $binDir -ne $plainDir) {
        $schemaFiles = @(Get-ChildItem -Path $plainDir -Filter *.schema.json -ErrorAction SilentlyContinue)
    }
    foreach ($f in $schemaFiles) { Copy-Item $f.FullName (Join-Path $stage $f.Name) }

    # 原生运行库（如 ONNX Runtime 的 onnxruntime.dll）复制到包根目录，与端口 dll 同目录
    $nativeDir = Join-Path $binDir "runtimes\win-x64\native"
    if (Test-Path $nativeDir) {
        foreach ($f in Get-ChildItem -Path $nativeDir -Filter *.dll) {
            if (Test-Path (Join-Path $stage $f.Name)) { continue }
            Copy-Item $f.FullName (Join-Path $stage $f.Name)
        }
    }

    $zipPath = Join-Path $packages $ZipName
    [System.IO.Compression.ZipFile]::CreateFromDirectory($stage, $zipPath)
    Remove-Item -Recurse -Force $stage
    Write-Host "已打包: $ZipName ($([math]::Round((Get-Item $zipPath).Length/1KB,1)) KB)"
}

Pack-Port -ProjectDir (Join-Path $root 'ports\LMStudioModel') -ZipName 'LMStudio服务端端口.zip'
Pack-Port -ProjectDir (Join-Path $root 'ports\DeepSeekModel') -ZipName 'DeepSeek服务端端口.zip'
Pack-Port -ProjectDir (Join-Path $root 'ports\NapCatClient') -ZipName 'NapCat客户端端口.zip'
Pack-Port -ProjectDir (Join-Path $root 'ports\SnowLumaClient') -ZipName 'SnowLuma客户端端口.zip'
Pack-Port -ProjectDir (Join-Path $root 'ports\ChatQQClient') -ZipName 'ChatQQ客户端端口.zip'
Pack-Port -ProjectDir (Join-Path $root 'ports\OfficialQQClient') -ZipName '官方QQBot客户端端口.zip'
Pack-Port -ProjectDir (Join-Path $root 'ports\PromptTools') -ZipName '提示词工具集.zip'
Pack-Port -ProjectDir (Join-Path $root 'ports\RagTools') -ZipName 'RAG记忆工具集.zip'
Pack-Port -ProjectDir (Join-Path $root 'ports\UtilityTools') -ZipName '实用小工具.zip'
Pack-Port -ProjectDir (Join-Path $root 'ports\WebTools') -ZipName '联网检索工具集.zip'
Pack-Port -ProjectDir (Join-Path $root 'ports\SandboxTools') -ZipName '沙箱工具集.zip'
Pack-Port -ProjectDir (Join-Path $root 'ports\QQFileTools') -ZipName 'QQ文件上传工具集_QQ专属.zip'
Pack-Port -ProjectDir (Join-Path $root 'ports\ImageTools') -ZipName '历史图片读取工具集.zip'
Pack-Port -ProjectDir (Join-Path $root 'ports\PersonaTools') -ZipName '拟人化工具集.zip'
Pack-Port -ProjectDir (Join-Path $root 'ports\QQGroupFileTools') -ZipName 'QQ群文件工具集_QQ专属.zip'

Write-Host "全部端口包已生成于: $packages"
