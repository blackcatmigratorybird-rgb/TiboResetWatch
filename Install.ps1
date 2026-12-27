[CmdletBinding()]
param([switch]$Uninstall, [switch]$ArmShutdownOnce)

$ErrorActionPreference = 'Stop'
$root = [System.IO.Path]::GetFullPath((Join-Path ([Environment]::GetFolderPath('LocalApplicationData')) 'TiboResetWatch'))
$app = Join-Path $root 'app'
$exe = Join-Path $app 'TiboResetWatch.exe'
$desktopEntry = 'Tibo 额度提醒.lnk'
$startup = Join-Path ([Environment]::GetFolderPath('Startup')) $desktopEntry
$startMenu = Join-Path ([Environment]::GetFolderPath('Programs')) $desktopEntry
$off = Join-Path $root 'startup-off.lnk'
$shell = New-Object -ComObject WScript.Shell
$files = @('TiboResetWatch.exe','TiboResetWatch.dll','TiboResetWatch.runtimeconfig.json','TiboResetWatch.deps.json')

function Test-TiboOwnedLink([string]$LinkPath) {
    if (-not (Test-Path -LiteralPath $LinkPath -PathType Leaf)) { return $false }
    $shortcut = $shell.CreateShortcut($LinkPath)
    if ($shortcut.TargetPath -ne $exe) { throw "已有同名快捷方式指向其他程序，未修改 $LinkPath" }
    return $true
}

function Stop-TiboLocalApp {
    $running = @(Get-Process -Name 'TiboResetWatch' -ErrorAction SilentlyContinue | Where-Object { $_.Path -eq $exe -and $_.SessionId -eq [Diagnostics.Process]::GetCurrentProcess().SessionId })
    if ($running.Count -gt 0) {
        $signal = [Threading.EventWaitHandle]::OpenExisting('Local\TiboResetWatch.Stop')
        try { $null = $signal.Set() } finally { $signal.Dispose() }
        foreach ($instance in $running) {
            if (-not $instance.WaitForExit(8000)) { throw '请从托盘退出 Tibo 额度提醒后再试。' }
        }
    }
}

foreach ($folder in @($root, $app)) {
    if ((Test-Path -LiteralPath $folder) -and ((Get-Item -LiteralPath $folder -Force).Attributes -band [IO.FileAttributes]::ReparsePoint)) {
        throw "安装目录是链接，未修改 $folder"
    }
}
foreach ($link in @($startup, $startMenu, $off)) { $null = Test-TiboOwnedLink $link }

if ($Uninstall) {
    Stop-TiboLocalApp
    foreach ($link in @($startup, $startMenu, $off)) {
        if (Test-TiboOwnedLink $link) { Remove-Item -LiteralPath $link }
    }
    $owned = @($files | ForEach-Object { Join-Path $app $_ }) + @('state.json','state.json.tmp','quota-status.json','quota-status.json.tmp' | ForEach-Object { Join-Path $root $_ })
    foreach ($item in $owned) {
        if (Test-Path -LiteralPath $item -PathType Leaf) { Remove-Item -LiteralPath $item }
    }
    foreach ($folder in @($app, $root)) {
        if ((Test-Path -LiteralPath $folder -PathType Container) -and -not (Get-ChildItem -LiteralPath $folder -Force)) {
            [System.IO.Directory]::Delete($folder, $false)
        }
    }
    Write-Output '已移除本机 Tibo 额度提醒和登录启动项。'
    return
}

$out = Join-Path $PSScriptRoot 'release'
$project = Join-Path $PSScriptRoot 'TiboResetWatch.csproj'
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
dotnet publish $project -c Release --no-self-contained -o $out --nologo -v:minimal
if ($LASTEXITCODE -ne 0) { throw '生成失败，未更改本机安装。' }
foreach ($name in $files) {
    if (-not (Test-Path -LiteralPath (Join-Path $out $name) -PathType Leaf)) { throw "缺少文件 $name" }
}
Stop-TiboLocalApp
$null = [System.IO.Directory]::CreateDirectory($app)
foreach ($name in $files) { Copy-Item -LiteralPath (Join-Path $out $name) -Destination (Join-Path $app $name) -Force }

function New-TiboShortcut([string]$Path, [string]$Options) {
    $shortcut = $shell.CreateShortcut($Path)
    $shortcut.TargetPath = $exe
    $shortcut.WorkingDirectory = $app
    $shortcut.Arguments = $Options
    $shortcut.Description = '每天首次使用 ChatGPT 时查看 Tibo 的公开额度重置消息'
    $shortcut.Save()
}
if (-not (Test-Path -LiteralPath $off)) { New-TiboShortcut $startup '--startup' }
New-TiboShortcut $startMenu '--show'
$launchOption = if ($ArmShutdownOnce) { '--arm-shutdown-once' } else { '--startup' }
$instance = Start-Process -FilePath $exe -ArgumentList $launchOption -WindowStyle Hidden -WorkingDirectory $app -PassThru
if ($instance.WaitForExit(1700)) { throw '未能启动 Tibo 额度提醒，请检查运行环境。' }
Write-Output "已启动 Tibo 额度提醒（PID $($instance.Id)）"
Write-Output "登录时启动 $((Test-TiboOwnedLink $startup))"
Write-Output "开始菜单 $((Test-TiboOwnedLink $startMenu))"
