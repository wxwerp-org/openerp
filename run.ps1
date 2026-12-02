# OpenERP 启动器：run.bat 调用本脚本。
# 用法：run.bat [start|restart|stop|status] [-Mode auto|wsl|native] [-NoBrowser]
#   start    启动（已在运行就只同步文件，前端会热更新）。默认动作
#   restart  同步 + 编译检查 + 重启（改了后端后用）
#   stop     停止
#   status   查看是否在运行以及地址
# 端口固定：前端 5390、后端 5201、Aspire 控制台 17000，重启后不会变。
# 本脚本不会使用 --isolated（它会随机端口并隔离数据，地址就会变）。
param(
    [Parameter(Position = 0)]
    [ValidateSet('start', 'restart', 'stop', 'status')]
    [string]$Action = 'start',
    [ValidateSet('auto', 'wsl', 'native')]
    [string]$Mode = 'auto',
    [switch]$NoBrowser
)

$ErrorActionPreference = 'Continue'
[Console]::OutputEncoding = [Text.Encoding]::UTF8
$repoRoot = Split-Path -Parent $MyInvocation.MyCommand.Path
Set-Location $repoRoot

$ports = [ordered]@{ '前端' = 5390; '后端' = 5201; 'Aspire 控制台' = 17000 }
$webUrl = 'https://localhost:5390'
$apiUrl = 'https://localhost:5201'
$dashUrl = 'https://localhost:17000'

function Write-Step($text) { Write-Host $text -ForegroundColor Cyan }
function Write-Ok($text)   { Write-Host $text -ForegroundColor Green }
function Write-Warn2($text) { Write-Host $text -ForegroundColor Yellow }
function Write-Err($text)  { Write-Host $text -ForegroundColor Red }

# ---- 从 Windows 一侧检查地址是否能打开（开发证书自签，跳过校验）----
if (-not ('OpenErpTrustAll' -as [type])) {
    Add-Type -TypeDefinition @'
using System.Net;
using System.Net.Security;
using System.Security.Cryptography.X509Certificates;
public static class OpenErpTrustAll {
    public static void Enable() {
        ServicePointManager.SecurityProtocol = SecurityProtocolType.Tls12;
        ServicePointManager.ServerCertificateValidationCallback = delegate (object s, X509Certificate c, X509Chain ch, SslPolicyErrors e) { return true; };
    }
}
'@
}
[OpenErpTrustAll]::Enable()

function Get-HttpCode($url) {
    # 用 HttpWebRequest 并关闭自动跳转：控制台地址会返回 302，也算能打开
    try {
        $req = [System.Net.HttpWebRequest]::Create($url)
        $req.Timeout = 5000
        $req.AllowAutoRedirect = $false
        $res = $req.GetResponse()
        $code = [int]$res.StatusCode
        $res.Close()
        return $code
    } catch [System.Net.WebException] {
        if ($_.Exception.Response) { return [int]$_.Exception.Response.StatusCode }
        return 0
    } catch { return 0 }
}

function Test-Healthy {
    return ((Get-HttpCode "$webUrl/") -eq 200) -and ((Get-HttpCode "$apiUrl/health") -eq 200)
}

function Show-Addresses {
    Write-Host ''
    Write-Host '访问地址（端口固定，重启不变）：' -ForegroundColor White
    Write-Host ("  前端页面      {0}   [{1}]" -f $webUrl, (Get-HttpCode "$webUrl/"))
    Write-Host ("  后端接口      {0}   [{1}]" -f $apiUrl, (Get-HttpCode "$apiUrl/health"))
    Write-Host ("  Aspire 控制台 {0}   [{1}]" -f $dashUrl, (Get-HttpCode "$dashUrl/"))
    Write-Host '  订单同步页    https://localhost:5390/order/sync'
    Write-Host '登录要你自己来：第一次打开会让你设置管理员密码，设好后用 admin 登录。' -ForegroundColor Gray
}

# ---- 端口占用检查：不是我们自己的实例占着，就提示，不乱杀进程 ----
function Test-PortsFree {
    $busy = @()
    foreach ($name in $ports.Keys) {
        $p = $ports[$name]
        $conn = Get-NetTCPConnection -State Listen -LocalPort $p -ErrorAction SilentlyContinue | Select-Object -First 1
        if ($conn) {
            $proc = Get-Process -Id $conn.OwningProcess -ErrorAction SilentlyContinue
            $busy += [pscustomobject]@{ Name = $name; Port = $p; Pid = $conn.OwningProcess; Proc = if ($proc) { $proc.ProcessName } else { '?' } }
        }
    }
    return $busy
}

# ---- 找一个装了 aspire 的 WSL 发行版 ----
function Find-WslDistro {
    if (-not (Get-Command wsl.exe -ErrorAction SilentlyContinue)) { return $null }
    $wanted = $env:OPENERP_WSL_DISTRO
    $cfg = Join-Path $repoRoot '.local\run.config'
    if (-not $wanted -and (Test-Path $cfg)) {
        $line = Get-Content $cfg -Encoding UTF8 | Where-Object { $_ -match '^\s*distro\s*=' } | Select-Object -First 1
        if ($line) { $wanted = ($line -split '=', 2)[1].Trim() }
    }
    $old = [Console]::OutputEncoding
    [Console]::OutputEncoding = [Text.Encoding]::Unicode
    $list = (& wsl.exe -l -q 2>$null) | ForEach-Object { $_.Trim([char]0, ' ', "`r", "`n") } | Where-Object { $_ }
    [Console]::OutputEncoding = $old
    if ($wanted) { return $(if ($list -contains $wanted) { $wanted } else { $null }) }
    foreach ($d in $list) {
        if ($d -like 'docker-desktop*') { continue }
        & wsl.exe -d $d --exec bash -c 'export PATH=$HOME/.local/bin:$HOME/.dotnet:$PATH; command -v aspire >/dev/null' 2>$null
        if ($LASTEXITCODE -eq 0) { return $d }
    }
    return $null
}

function Test-NativeTools {
    $dn = Get-Command dotnet -ErrorAction SilentlyContinue
    $as = Get-Command aspire -ErrorAction SilentlyContinue
    if (-not $dn -or -not $as) { return $false }
    $v = & dotnet --version 2>$null
    return $v -like '10.*'
}

function Invoke-Wsl($distro, $act) {
    $winScript = Join-Path $repoRoot 'scripts\wsl-dev.sh'
    $wslScript = (& wsl.exe -d $distro --exec wslpath -a ($winScript -replace '\\', '/')).Trim()
    $wslRoot = (& wsl.exe -d $distro --exec wslpath -a ($repoRoot -replace '\\', '/')).Trim()
    # 脚本在 Windows 上可能被换成 CRLF，先去掉 \r 再交给 bash
    & wsl.exe -d $distro --exec bash -c "tr -d '\r' < '$wslScript' | bash -s -- '$wslRoot' $act" | Out-Host
    return [int]$LASTEXITCODE
}

function Invoke-Native($act) {
    switch ($act) {
        'status' { if (Test-Healthy) { Write-Ok 'RUNNING' } else { Write-Warn2 'STOPPED' }; return 0 }
        'stop'   { & aspire stop | Out-Host; return 0 }
        default {
            if ($act -eq 'start' -and (Test-Healthy)) { Write-Ok '已在运行：前端改动会热更新；改了后端请用 run.bat restart。'; return 0 }
            Write-Step '编译检查……'
            & dotnet build OpenERP.Api -v q 2>&1 | Select-Object -Last 3 | Out-Host
            if ($LASTEXITCODE -ne 0) { Write-Err '后端编译失败，请先修复。'; return 2 }
            & aspire stop 2>&1 | Out-Null
            Write-Step '启动（无 Docker 的 native 方式，端口固定）……'
            & aspire start --launch-profile native 2>&1 | Out-Null
            if ($LASTEXITCODE -ne 0) { Write-Err 'aspire start 失败。'; return 3 }
            Write-Step '等待服务就绪（首次可能要几分钟）……'
            for ($i = 0; $i -lt 120; $i++) { if (Test-Healthy) { return 0 }; Start-Sleep -Seconds 4 }
            Write-Err '等待超时，服务没有就绪。'
            return 4
        }
    }
}

# ================= 主流程 =================
Write-Host ''
Write-Host '================ OpenERP 启动器 ================' -ForegroundColor Cyan

# 决定运行方式
$distro = $null
$useMode = $Mode
if ($useMode -eq 'auto' -or $useMode -eq 'wsl') { $distro = Find-WslDistro }
if ($useMode -eq 'auto') {
    if ($distro) { $useMode = 'wsl' }
    elseif (Test-NativeTools) { $useMode = 'native' }
    else {
        Write-Err '没有找到可用的运行环境：'
        Write-Host '  - 没有装了 aspire 的 WSL 发行版；'
        Write-Host '  - 本机也没有 .NET 10 SDK 和 Aspire CLI。'
        Write-Host '请先阅读 START-HERE.md 的“没有 WSL / Docker 时怎么办”，装好 .NET 10、Node 26、pnpm 11.16.0、Aspire CLI 17.0.0 后再运行本脚本（无 Docker 的 native 方式）。' -ForegroundColor Yellow
        exit 1
    }
}
if ($useMode -eq 'wsl' -and -not $distro) { Write-Err '没找到装了 aspire 的 WSL 发行版（可在 .local\run.config 里写 distro=名称，或设环境变量 OPENERP_WSL_DISTRO）。'; exit 1 }
if ($useMode -eq 'native' -and -not (Test-NativeTools)) { Write-Err '本机缺少 .NET 10 SDK 或 Aspire CLI，见 START-HERE.md。'; exit 1 }
Write-Host ("运行方式：{0}{1}" -f $useMode, $(if ($distro -and $useMode -eq 'wsl') { "（WSL：$distro）" } else { '' })) -ForegroundColor Gray

# 启动前检查固定端口是否被别的程序占了（status/stop 不检查）
if ($Action -in 'start', 'restart' -and -not (Test-Healthy)) {
    $busy = Test-PortsFree
    # WSL 方式下，WSL 的转发进程占着这些端口是正常的；只有不是我们自己的实例才算冲突
    $foreign = $busy | Where-Object { $_.Proc -notmatch 'wsl|wslrelay|wslhost|dcp|dotnet|node|aspire|OpenERP|vmmem|com\.docker|docker' }
    if ($foreign) {
        Write-Err '固定端口被别的程序占用了，为避免端口变化我不会自动换端口：'
        $foreign | ForEach-Object { Write-Host ("  端口 {0}（{1}）被 {2}（PID {3}）占用" -f $_.Port, $_.Name, $_.Proc, $_.Pid) }
        Write-Host '请先关掉它们再运行。' -ForegroundColor Yellow
        exit 5
    }
}

$act = $Action
$rc = 0
if ($useMode -eq 'wsl') { $rc = Invoke-Wsl $distro $(if ($act -eq 'start') { 'up' } else { $act }) }
else { $rc = Invoke-Native $act }

if ($rc -ne 0) { Write-Err ("失败（退出码 {0}）" -f $rc); exit $rc }

switch ($act) {
    'stop'   { Write-Ok '已停止。'; exit 0 }
    'status' { Show-Addresses; exit 0 }
    default {
        # 从 Windows 一侧再确认一次：浏览器真的能打开
        $ok = $false
        for ($i = 0; $i -lt 15; $i++) { if (Test-Healthy) { $ok = $true; break }; Start-Sleep -Seconds 2 }
        if (-not $ok) { Write-Warn2 '服务在运行，但从 Windows 访问 localhost 失败（可能是 WSL 的 localhost 转发没开）。可以在 WSL 里用浏览器，或重启 WSL 后再试。' }
        Show-Addresses
        if ($ok -and -not $NoBrowser) { Start-Process $webUrl }
        exit 0
    }
}
