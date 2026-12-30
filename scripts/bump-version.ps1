# bump-version.ps1 —— 版本号一键自动升级；用法: powershell -File scripts\bump-version.ps1 1.0.2
param([string]$NewVersion)
$ErrorActionPreference = 'Stop'

if ([string]::IsNullOrWhiteSpace($NewVersion)) {
    throw "用法: bump-version.ps1 <新版本号>  例如: 1.0.2"
}
if ($NewVersion -notmatch '^\d+\.\d+\.\d+$') {
    throw "版本号格式必须为 X.Y.Z，例如 1.0.2"
}

$root = if ($MyInvocation.MyCommand.Path) {
    Split-Path -Parent (Split-Path -Parent $MyInvocation.MyCommand.Path)
} else {
    Split-Path -Parent $PSScriptRoot
}

function Patch-File([string]$Path, [string]$Pattern, [string]$Replacement) {
    if (-not (Test-Path $Path)) { throw "文件不存在: $Path" }
    $text = [System.IO.File]::ReadAllText($Path)
    $new = [regex]::Replace($text, $Pattern, $Replacement)
    if ($new -eq $text) { Write-Host "跳过(已是目标版本): $Path"; return }
    [System.IO.File]::WriteAllText($Path, $new, (New-Object System.Text.UTF8Encoding $true))
    Write-Host "已更新: $Path"
}

foreach ($csproj in Get-ChildItem $root -Recurse -Filter *.csproj) {
    if ($csproj.FullName -like "*\ports\*") { continue }   # 端口版本独立演进，不随主程式统一
    if ((Get-Content $csproj.FullName -Raw) -notmatch '<Version>') { continue }
    Patch-File $csproj.FullName '(?<=<Version>)[^<]+(?=</Version>)' $NewVersion
}

[System.IO.File]::WriteAllText((Join-Path $root 'version.txt'), $NewVersion + "`r`n", (New-Object System.Text.UTF8Encoding $true))

# Win/Shell 界面版本号已改为运行时读程序集信息版本（csproj Version 属性驱动），无需单独替换
Write-Host "版本已统一升级为 $NewVersion"
