# 一键打包（.NET 8 + Windows App SDK）：Release 发布 → 解析版本号 → 产出可分发文件夹 + zip + sha256（可选签名）。
# 人类与 CI 共用；CI 的签名凭证全部经环境变量交给 tools/sign.ps1（见其顶部的证书来源列表）。
# 兼容 Windows PowerShell 5.1 与 PowerShell 7：不使用三元运算符、??、-AsHashtable 等 PS7 专有语法。
#
# 与 .NET Framework 时代的区别：那时 Costura 把一切织进单文件 exe，所以发布件 = 1 个 exe。
# 现在应用自己是 .NET 8 程序（Windows App SDK 自带运行时），发布件必然是一整个文件夹
# （FluentMonitor.exe + 应用 DLL + WASDK 运行时），因此产物是 zip，且 zip 内含 sha256 文件。
[CmdletBinding()]
param(
    # 构建配置，默认 Release（Debug 产物不会被发布）
    [string]$Configuration = 'Release',
    # 产物目录，默认 <repo>\dist
    [string]$OutputDir = '',
    # 覆盖版本号；默认先读 csproj 的 <InformationalVersion>，没有再读 <Version>
    [string]$Version = '',
    # 连同 .NET 运行时一起打包（体积大，但目标机不需要装 .NET 8 Desktop Runtime）
    [switch]$SelfContained,
    # 经 tools/sign.ps1 -Require 签名；请求了签名却没配置证书时直接失败，绝不悄悄发未签名二进制
    [switch]$Sign,
    # 跳过 dotnet publish（复用已有发布目录：<OutputDir>\FluentMonitor-<ver>-x64）
    [switch]$SkipPublish
)

$ErrorActionPreference = 'Stop'
[Console]::OutputEncoding = [System.Text.Encoding]::UTF8
$OutputEncoding = [System.Text.Encoding]::UTF8

$repo = Split-Path -Parent $PSScriptRoot
if (-not $OutputDir) { $OutputDir = Join-Path $repo 'dist' }
if (-not [IO.Path]::IsPathRooted($OutputDir)) { $OutputDir = Join-Path $repo $OutputDir }

$utf8NoBom = New-Object System.Text.UTF8Encoding($false)

# 只读 csproj 文本取属性；版本号唯一来源仍是 csproj，本脚本不改它。
function Read-CsprojProperty([string]$Path, [string]$Name) {
    $text = [IO.File]::ReadAllText($Path, [Text.Encoding]::UTF8)
    $m = [regex]::Match($text, "<$Name>\s*([^<]+?)\s*</$Name>")
    if ($m.Success) { return $m.Groups[1].Value.Trim() }
    return ''
}

# 清单里记仓库相对路径（用 / 分隔），CI 的后续步骤直接消费，不再自己拼产物名。
# 不能用 [IO.Path]::GetRelativePath —— 那是 .NET Core 才有的 API，PS 5.1 跑不了。
function Get-RepoRelative([string]$Path, [string]$Root) {
    $full = [IO.Path]::GetFullPath($Path)
    $rootFull = [IO.Path]::GetFullPath($Root)
    $sep = [string][IO.Path]::DirectorySeparatorChar
    if (-not $rootFull.EndsWith($sep)) { $rootFull = $rootFull + $sep }
    if ($full.StartsWith($rootFull, [StringComparison]::OrdinalIgnoreCase)) {
        return $full.Substring($rootFull.Length).Replace('\', '/')
    }
    return $full
}

# 一个目录的字节总量，用于清单里报告发布件大小。
function Get-DirectorySize([string]$Path) {
    $sum = 0
    Get-ChildItem -LiteralPath $Path -Recurse -File | ForEach-Object { $sum += $_.Length }
    return $sum
}

try {
    # 1. 解析版本号：-Version > <InformationalVersion> > <Version>
    $ver = $Version.Trim()
    $csproj = Join-Path $repo 'FluentMonitor.csproj'
    if (-not $ver) {
        foreach ($prop in @('InformationalVersion', 'Version')) {
            $value = Read-CsprojProperty $csproj $prop
            if ($value) { $ver = $value; break }
        }
    }
    if (-not $ver) { throw "无法确定版本号：$csproj 缺少 <InformationalVersion>/<Version>，请用 -Version 指定" }
    if ($ver -match '[\\/:*?"<>|]') { throw "版本号含非法路径字符：$ver" }

    New-Item -ItemType Directory -Force -Path $OutputDir | Out-Null
    $baseName = "FluentMonitor-$ver-x64"
    $payload = Join-Path $OutputDir $baseName
    $zipOut = Join-Path $OutputDir "$baseName.zip"
    $shaOut = Join-Path $OutputDir "$baseName.zip.sha256"
    $exeShaOut = Join-Path $OutputDir "$baseName.exe.sha256"
    $signingOut = Join-Path $OutputDir "$baseName.signing.txt"
    $manifestOut = Join-Path $OutputDir 'pack-manifest.txt'
    $exeOut = Join-Path $payload 'FluentMonitor.exe'

    # 2. 发布（WASDK 运行时自带；.NET 运行时可选自带）
    if (-not $SkipPublish) {
        # 先确保原生 Win11 XAML TAP (FluentMonitor.TaskbarTap.dll) 已建置，供 CopyTaskbarTapToPublish 納入發佈包
        $tapBuild = Join-Path $repo 'tools\TaskbarTap\build.ps1'
        $tapDir = Join-Path $repo 'tools\TaskbarTap'
        $tapDll = Join-Path $repo 'tools\TaskbarTap\bin\x64\FluentMonitor.TaskbarTap.dll'
        $tapNeedsBuild = $false
        if (Test-Path -LiteralPath $tapBuild) {
            if (-not (Test-Path -LiteralPath $tapDll)) {
                $tapNeedsBuild = $true
            } else {
                $dllTime = (Get-Item -LiteralPath $tapDll).LastWriteTimeUtc
                $newestSrc = Get-ChildItem -LiteralPath $tapDir -File | Where-Object { $_.Extension -in @('.cpp', '.h', '.def') } | Sort-Object LastWriteTimeUtc -Descending | Select-Object -First 1
                if ($newestSrc -and $newestSrc.LastWriteTimeUtc -gt $dllTime) { $tapNeedsBuild = $true }
            }
        }
        if ($tapNeedsBuild) {
            Write-Host "==> building FluentMonitor.TaskbarTap.dll"
            & $tapBuild
        }

        if (Test-Path -LiteralPath $payload) { Remove-Item -LiteralPath $payload -Recurse -Force }

        $args = @(
            'publish', $csproj,
            '-c', $Configuration,
            '-r', 'win-x64',
            ('-p:WindowsAppSDKSelfContained=' + $(if ($SelfContained) { 'true' } else { 'false' })),
            '-p:WindowsPackageType=None',
            '-p:DebugType=None',
            '-p:DebugSymbols=false',
            '-o', $payload
        )
        if ($SelfContained) { $args += @('--self-contained', 'true') }
        else { $args += @('--self-contained', 'false') }

        Write-Host "==> dotnet $($args -join ' ')"
        Push-Location -LiteralPath $repo
        try {
            & dotnet @args
            $publishExit = $LASTEXITCODE
        } finally {
            Pop-Location
        }
        if ($publishExit -ne 0) { throw "dotnet publish 失败（exit $publishExit）" }
    }

    if (-not (Test-Path -LiteralPath $exeOut)) {
        throw "发布目录缺少 FluentMonitor.exe：$payload（先跑 dotnet publish，或去掉 -SkipPublish）"
    }
    # 发布目录里不要混进调试符号
    Get-ChildItem -LiteralPath $payload -Filter *.pdb -Recurse -File -ErrorAction SilentlyContinue |
        ForEach-Object { Remove-Item -LiteralPath $_.FullName -Force }

    # 3. 签名（必须在算 sha256 之前：发布出去的校验和必须对应发布出去的二进制）
    $signed = $false
    if ($Sign) {
        $signParams = @{ File = $exeOut; Require = $true }
        # CI 把 base64 的 pfx 放进 SIGN_PFX_BASE64；sign.ps1 自己解码到 $env:TEMP 临时文件并在 finally 删除
        if ($env:SIGN_PFX_BASE64) { $signParams['PfxBase64'] = $env:SIGN_PFX_BASE64 }
        & (Join-Path $PSScriptRoot 'sign.ps1') @signParams

        $sig = Get-AuthenticodeSignature -LiteralPath $exeOut
        if (-not $sig.SignerCertificate) { throw "签名后仍无签名证书：$exeOut（sign.ps1 应已抛错）" }
        if ($sig.Status -eq 'HashMismatch') { throw "签名后哈希不匹配：$exeOut" }
        $signed = $true

        $timestamped = $false
        if ($sig.TimeStamperCertificate) { $timestamped = $true }
        $signingLines = @(
            "File: FluentMonitor.exe"
            "Subject: $($sig.SignerCertificate.Subject)"
            "Thumbprint: $($sig.SignerCertificate.Thumbprint)"
            "Status: $($sig.Status)"
            "Timestamped: $(if ($timestamped) { 'yes' } else { 'no' })"
        )
        [IO.File]::WriteAllLines($signingOut, [string[]]$signingLines, $utf8NoBom)
        Write-Host "==> signed: $($sig.SignerCertificate.Subject) (timestamp: $(if ($timestamped) { 'yes' } else { 'no' }))"
    }

    # 4. sha256：exe 自己一份（装到本机后核对用），整包一份（发布用）
    $exeHash = (Get-FileHash -LiteralPath $exeOut -Algorithm SHA256).Hash.ToUpperInvariant()
    [IO.File]::WriteAllText($exeShaOut, "$exeHash  FluentMonitor.exe`n", $utf8NoBom)
    # zip 是把 exe 的 sha256 一起带进去的，所以先进包再算包哈希
    $payloadShaName = 'FluentMonitor.exe.sha256'
    Copy-Item -LiteralPath $exeShaOut -Destination (Join-Path $payload $payloadShaName) -Force
    [IO.File]::WriteAllText((Join-Path $payload 'VERSION.txt'), "$ver`n", $utf8NoBom)

    if (Test-Path -LiteralPath $zipOut) { Remove-Item -LiteralPath $zipOut -Force }
    Compress-Archive -Path (Join-Path $payload '*') -DestinationPath $zipOut -CompressionLevel Optimal
    $zipHash = (Get-FileHash -LiteralPath $zipOut -Algorithm SHA256).Hash.ToUpperInvariant()
    [IO.File]::WriteAllText($shaOut, "$zipHash  $baseName.zip`n", $utf8NoBom)
    Write-Host "==> zipped $zipOut"
    Write-Host "==> exe sha256: $exeHash"
    Write-Host "==> zip sha256: $zipHash"

    # 5. 机器可读清单：CI 唯一消费入口（产物名、校验和文件、签名状态、解包后的 exe 名）
    $manifest = [ordered]@{
        VERSION     = $ver
        ZIP         = (Get-RepoRelative $zipOut $repo)
        ZIP_SHA256  = $zipHash
        SHA256_FILE = (Get-RepoRelative $shaOut $repo)
        EXE_SHA256  = $exeHash
        EXE_IN_ZIP  = 'FluentMonitor.exe'
        SELFCONTAINED = $(if ($SelfContained) { 'yes' } else { 'no' })
        ZIPBYTES    = (Get-Item -LiteralPath $zipOut).Length
        SIGNED      = $(if ($signed) { 'yes' } else { 'no' })
    }
    if ($signed) { $manifest['SIGNING_FILE'] = (Get-RepoRelative $signingOut $repo) }

    $manifestLines = foreach ($key in $manifest.Keys) { "$key=$($manifest[$key])" }
    [IO.File]::WriteAllLines($manifestOut, [string[]]$manifestLines, $utf8NoBom)

    # 6. 摘要表
    Write-Host ''
    Write-Host "PACK OK  $baseName"
    Write-Host "  payload : $payload"
    Write-Host "  zip     : $zipOut ($([math]::Round($manifest.ZIPBYTES / 1MB, 2)) MB)"
    Write-Host "  exe sha : $exeHash"
    Write-Host "  signed  : $($manifest.SIGNED)"
    Write-Host "  manifest: $manifestOut"
}
catch {
    Write-Host "PACK FAILED: $($_.Exception.Message)"
    exit 1
}
