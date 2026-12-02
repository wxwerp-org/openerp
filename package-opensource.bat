@echo off
rem Package the current repository into a zip for open-source release.
rem Usage: package-opensource.bat [force]
rem   force : still produce the zip even if forbidden strings are found (not recommended)
setlocal
cd /d "%~dp0"
chcp 65001 >nul
set "PKG_FORCE=%~1"
powershell -NoProfile -ExecutionPolicy Bypass -Command "$s=[IO.File]::ReadAllText('%~f0',[Text.Encoding]::UTF8); $i=$s.LastIndexOf('#PS-BEGIN#'); Invoke-Expression $s.Substring($i)"
set "RC=%ERRORLEVEL%"
echo.
pause
exit /b %RC%

#PS-BEGIN#
# ============================================================================
# 把当前目录打包成 zip，用于开放源码发布。
#   1. 文件清单来自 git：已跟踪的文件 + 未跟踪但没被 .gitignore 忽略的文件，
#      所以 .gitignore 里忽略的东西（.env、bin、obj、node_modules、temp、.local 等）自动不会进包。
#   2. 再额外排除一批不该给开源用户看的目录和文件（见下面的列表）。
#   3. 打包后扫描内容：若发现 .local/forbidden-strings.txt 里列出的内部信息（域名、服务器地址等），
#      默认删除压缩包并报错；确认无误可用「package-opensource.bat force」强制生成。
#   4. zip 生成在仓库的上一级目录，不会被包进自己。不包含 .git（历史里可能有内部信息）。
# ============================================================================
$ErrorActionPreference = 'Stop'
[Console]::OutputEncoding = [Text.Encoding]::UTF8
Add-Type -AssemblyName System.IO.Compression
Add-Type -AssemblyName System.IO.Compression.FileSystem

try {
    $root = (Get-Location).Path
    if (-not (Get-Command git -ErrorAction SilentlyContinue)) { throw '没有找到 git，请先安装 Git for Windows。' }
    if (-not (Test-Path -LiteralPath (Join-Path $root '.git'))) { throw '请把这个 bat 放在仓库根目录运行（没找到 .git）。' }

    # ---- 额外排除（路径里任意一级目录叫这些名字，就整个目录不要）----
    $excludeDirs = @('.git', '.local', '.claude', '.vs', '.idea', '.vscode-test',
                     'node_modules', 'bin', 'obj', 'dist', '.openerp', '.superpowers', 'TestResults')
    # ---- 额外排除的文件名（通配符，不区分大小写）----
    $excludeFiles = @('.env', '.env.*', '*.user', '*.log', '*.pem', '*.key', '*.pfx', 'secrets.json',
                      '*.esproj.user', 'Thumbs.db', '.DS_Store',
                      '_*.cjs', 'package-opensource.bat')   # 本机临时脚本和打包脚本本身不进包
    $keepFiles = @('.env.example')   # 例外：示例配置要保留

    $all = & git -c core.quotepath=off ls-files --cached --others --exclude-standard
    if ($LASTEXITCODE -ne 0) { throw 'git ls-files 执行失败。' }
    $all = $all | Where-Object { $_ } | Sort-Object -Unique

    $include = New-Object System.Collections.Generic.List[string]
    $skippedMissing = 0; $skippedRule = 0
    foreach ($rel in $all) {
        $full = Join-Path $root ($rel -replace '/', '\')
        if (-not (Test-Path -LiteralPath $full -PathType Leaf)) { $skippedMissing++; continue }   # 已删除或目录
        $parts = $rel -split '/'
        $name = $parts[-1]
        $bad = $false
        if ($parts.Count -gt 1) {
            foreach ($d in $parts[0..($parts.Count - 2)]) { if ($excludeDirs -contains $d) { $bad = $true; break } }
        }
        # temp 只排除仓库根目录的 temp/；src/mock/temp 这类源码目录必须保留
        if ($parts.Count -gt 1 -and $parts[0] -eq 'temp') { $bad = $true }
        if (-not $bad -and ($keepFiles -notcontains $name)) {
            foreach ($p in $excludeFiles) { if ($name -like $p) { $bad = $true; break } }
        }
        if ($bad) { $skippedRule++; continue }
        $include.Add($rel)
    }
    if ($include.Count -eq 0) { throw '没有可打包的文件。' }

    # ---- 内容扫描：内部信息不得出现在包里 ----
    $forbiddenFile = Join-Path $root '.local\forbidden-strings.txt'
    $forbidden = @()
    if (Test-Path -LiteralPath $forbiddenFile) {
        $forbidden = Get-Content -LiteralPath $forbiddenFile -Encoding UTF8 |
            ForEach-Object { $_.Trim() } | Where-Object { $_ -and -not $_.StartsWith('#') }
    }
    $hits = New-Object System.Collections.Generic.List[string]
    $binaryExt = '.png','.jpg','.jpeg','.gif','.ico','.webp','.woff','.woff2','.ttf','.eot','.mp4','.mp3','.zip','.pdf','.gz','.tar','.dll','.exe','.xlsx','.svg'
    if ($forbidden.Count -gt 0) {
        Write-Host ("正在扫描 {0} 个文件中是否含有内部信息……" -f $include.Count)
        foreach ($rel in $include) {
            $full = Join-Path $root ($rel -replace '/', '\')
            $ext = [IO.Path]::GetExtension($rel).ToLowerInvariant()
            if ($binaryExt -contains $ext) { continue }
            $info = Get-Item -LiteralPath $full
            if ($info.Length -gt 5MB) { continue }
            $text = [IO.File]::ReadAllText($full, [Text.Encoding]::UTF8)
            foreach ($f in $forbidden) {
                if ($text.IndexOf($f, [StringComparison]::OrdinalIgnoreCase) -ge 0) { $hits.Add("$rel  （含：$f）") ; break }
            }
        }
    } else {
        Write-Host '提示：没有找到 .local\forbidden-strings.txt，跳过内部信息扫描。' -ForegroundColor Yellow
    }
    if ($hits.Count -gt 0) {
        Write-Host ''
        Write-Host ("发现 {0} 个文件含有内部信息，不应出现在开放源码里：" -f $hits.Count) -ForegroundColor Red
        $hits | Select-Object -First 30 | ForEach-Object { Write-Host "  $_" -ForegroundColor Red }
        if ($hits.Count -gt 30) { Write-Host "  ……还有 $($hits.Count - 30) 个" -ForegroundColor Red }
        if ($env:PKG_FORCE -ne 'force') {
            Write-Host ''
            Write-Host '已停止，没有生成压缩包。请先清理这些文件；确认无误要强制打包，请运行：package-opensource.bat force' -ForegroundColor Red
            exit 2
        }
        Write-Host '已使用 force，继续打包。' -ForegroundColor Yellow
    }

    # ---- 生成 zip（放在上一级目录）----
    $folder = Split-Path -Leaf $root
    $stamp = Get-Date -Format 'yyyyMMdd-HHmm'
    $zipPath = Join-Path (Split-Path -Parent $root) ("{0}-opensource-{1}.zip" -f $folder, $stamp)
    if (Test-Path -LiteralPath $zipPath) { Remove-Item -LiteralPath $zipPath -Force }
    $zip = [IO.Compression.ZipFile]::Open($zipPath, [IO.Compression.ZipArchiveMode]::Create)
    try {
        $n = 0
        foreach ($rel in $include) {
            $full = Join-Path $root ($rel -replace '/', '\')
            [void][IO.Compression.ZipFileExtensions]::CreateEntryFromFile($zip, $full, "$folder/$rel", [IO.Compression.CompressionLevel]::Optimal)
            $n++
            if ($n % 500 -eq 0) { Write-Host ("  已写入 {0}/{1}" -f $n, $include.Count) }
        }
    } finally { $zip.Dispose() }

    $size = [math]::Round((Get-Item -LiteralPath $zipPath).Length / 1MB, 2)
    Write-Host ''
    Write-Host '打包完成。' -ForegroundColor Green
    Write-Host ("  文件：{0}" -f $zipPath)
    Write-Host ("  大小：{0} MB，共 {1} 个文件" -f $size, $include.Count)
    Write-Host ("  已排除：被规则排除 {0} 个，已删除或不存在 {1} 个" -f $skippedRule, $skippedMissing)
    Write-Host '  说明：不含 .git 历史、.local、temp、.env、构建产物和依赖目录。'
    exit 0
}
catch {
    Write-Host ''
    Write-Host ("出错：{0}" -f $_.Exception.Message) -ForegroundColor Red
    exit 1
}
