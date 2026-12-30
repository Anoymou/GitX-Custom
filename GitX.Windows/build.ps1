[CmdletBinding()]
param(
    [ValidateSet('Debug', 'Release')][string]$Configuration = 'Release',
    [switch]$Package,
    [string]$Version = ''
)

$ErrorActionPreference = 'Stop'
Push-Location (Resolve-Path "$PSScriptRoot/..")
try {
    foreach ($tool in 'dotnet', 'git', 'node', 'npm') {
        Get-Command $tool -ErrorAction Stop | Out-Null
    }
    if (-not [string]::IsNullOrWhiteSpace($Version)) {
        $version = $Version.Trim() -replace '^[vV]', ''
    }
    else {
        [xml]$project = Get-Content 'GitX.Windows/App/GitX.Windows.csproj'
        $version = ($project.Project.PropertyGroup.Version | Where-Object { $_ } | Select-Object -First 1)
    }
    if ([string]::IsNullOrWhiteSpace($version)) { throw 'Missing <Version> in GitX.Windows.csproj' }
    if ($version -notmatch '^\d+\.\d+\.\d+$') { throw "Invalid version '$version'. Expected SemVer format x.y.z." }

    Write-Host 'Preparing compact offline WebEditor assets (Monaco + Markdown/YAML/SVG)...'
    Push-Location 'GitX.Windows/WebEditor'
    try {
        if (Test-Path 'package-lock.json') {
            npm ci --no-audit --no-fund
        }
        else {
            npm install --no-audit --no-fund
        }
        if ($LASTEXITCODE -ne 0) { throw 'WebEditor npm install failed' }
        npm run prepare-assets
        if ($LASTEXITCODE -ne 0) { throw 'WebEditor prepare-assets failed' }
    }
    finally { Pop-Location }

    $out = Join-Path $PWD ".build/publish/win-x64/$Configuration"
    if ($Package -and (Test-Path $out)) {
        Remove-Item -Path $out -Recurse -Force
    }
    dotnet publish GitX.Windows/App/GitX.Windows.csproj -c $Configuration -r win-x64 --self-contained true -p:Platform=x64 -p:PublishTrimmed=false -p:PublishSingleFile=false -p:DebugType=none -p:DebugSymbols=false "-p:Version=$version" "-p:AssemblyVersion=$version.0" "-p:FileVersion=$version.0" -o $out
    if ($LASTEXITCODE -ne 0) { throw 'WinUI build failed' }

    # Prune debug symbols, XML doc files, and unused Windows App SDK / .NET localization folders
    # (GitX only ships English and Simplified Chinese UI).
    Write-Host 'Pruning unused symbols and non-EN/ZH locale packs from publish output...'
    $keptLocales = [System.Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
    foreach ($loc in @('en', 'en-US', 'zh-CN', 'zh-Hans')) { [void]$keptLocales.Add($loc) }
    $localePattern = '^[a-z]{2,3}(-[A-Za-z0-9]{2,8}){1,2}$'
    foreach ($dir in Get-ChildItem -Path $out -Directory) {
        if ($dir.Name -match $localePattern -and -not $keptLocales.Contains($dir.Name)) {
            Remove-Item -Path $dir.FullName -Recurse -Force
        }
    }
    foreach ($sym in Get-ChildItem -Path $out -Recurse -File -Include '*.pdb', '*.xml') {
        if ($sym.FullName -like '*\Assets\WebEditor\*') { continue }
        if ($sym.Extension -ieq '.pdb' -or (Test-Path ([System.IO.Path]::ChangeExtension($sym.FullName, '.dll')))) {
            Remove-Item -Path $sym.FullName -Force
        }
    }

    $required = @(
        (Join-Path $out 'GitX.exe'),
        (Join-Path $out 'resources.pri'),
        (Join-Path $out 'Microsoft.UI.Xaml.dll'),
        (Join-Path $out 'Assets/GitX.ico'),
        (Join-Path $out 'Assets/WebEditor/index.html'),
        (Join-Path $out 'Assets/WebEditor/editor.js'),
        (Join-Path $out 'Assets/WebEditor/preview.js'),
        (Join-Path $out 'Assets/WebEditor/vs/loader.js'),
        (Join-Path $out 'Assets/WebEditor/vendor/marked.min.js'),
        (Join-Path $out 'Assets/WebEditor/vendor/purify.min.js'),
        (Join-Path $out 'Assets/WebEditor/vendor/js-yaml.min.js')
    )
    foreach ($item in $required) {
        if (!(Test-Path $item)) {
            Write-Host '--- Existing .pri / .xbf files in publish output ---'
            Get-ChildItem -Path $out -Recurse -Include '*.pri', '*.xbf' -ErrorAction SilentlyContinue | ForEach-Object { Write-Host $_.FullName }
            throw "Missing required publish output: $item"
        }
    }

    $publishBytes = (Get-ChildItem -Path $out -Recurse -File | Measure-Object -Property Length -Sum).Sum
    Write-Host ("Publish directory size: {0:N1} MB" -f ($publishBytes / 1MB))

    dotnet run --project GitX.Windows/Tests -c $Configuration
    if ($LASTEXITCODE -ne 0) { throw 'GitX integration tests failed' }

    if ($Package) {
        Write-Host 'Running Windows startup smoke test...'
        $crashLog = Join-Path $env:LOCALAPPDATA 'GitX-Custom/crash.log'
        if (Test-Path $crashLog) { Remove-Item -Path $crashLog -Force }
        $prevNoDialog = $env:GITX_NO_ERROR_DIALOG
        $env:GITX_NO_ERROR_DIALOG = '1'
        $proc = $null
        try {
            $proc = Start-Process -FilePath (Join-Path $out 'GitX.exe') -WorkingDirectory $out -PassThru
            Start-Sleep -Seconds 4
            if ($proc.HasExited) {
                $exitCode = $proc.ExitCode
                $hexCode = '0x{0:X8}' -f ([uint32]([int64]$exitCode -band 0xFFFFFFFFL))
                Write-Host "::error::GitX.exe exited prematurely with exit code $exitCode ($hexCode)"
                if (Test-Path $crashLog) {
                    Write-Host '--- crash.log ---'
                    Get-Content -Path $crashLog
                }
                try {
                    Write-Host '--- Application Event Log ---'
                    Get-WinEvent -FilterHashtable @{ LogName = 'Application'; Level = 1, 2 } -MaxEvents 20 -ErrorAction SilentlyContinue |
                        Where-Object { $_.Message -match 'GitX' } |
                        Select-Object -First 5 |
                        Format-List TimeCreated, ProviderName, Id, Message | Out-String | Write-Host
                }
                catch { }
                throw "Startup smoke test failed (exit code $hexCode)"
            }
            Write-Host "Startup smoke test passed (PID $($proc.Id) stayed alive for 4s)."
        }
        finally {
            $env:GITX_NO_ERROR_DIALOG = $prevNoDialog
            if ($proc -and -not $proc.HasExited) {
                Stop-Process -Id $proc.Id -Force -ErrorAction SilentlyContinue
                Wait-Process -Id $proc.Id -Timeout 5 -ErrorAction SilentlyContinue
            }
        }

        $dist = Join-Path $PWD '.build/dist'
        New-Item -ItemType Directory -Force -Path $dist | Out-Null

        # 1. Portable ZIP wrapped in a single top-level GitX-Custom/ folder for clean extraction
        $portableName = "GitX-Custom-v$version-Windows-x64-portable.zip"
        $portableZip = Join-Path $dist $portableName
        $portableStageRoot = Join-Path $PWD '.build/portable-stage'
        $portableStageDir = Join-Path $portableStageRoot 'GitX-Custom'
        if (Test-Path $portableZip) { Remove-Item -Path $portableZip -Force }
        if (Test-Path $portableStageRoot) { Remove-Item -Path $portableStageRoot -Recurse -Force }
        New-Item -ItemType Directory -Force -Path $portableStageDir | Out-Null
        Copy-Item -Path (Join-Path $out '*') -Destination $portableStageDir -Recurse -Force
        Write-Host "Creating portable ZIP: $portableZip"
        try {
            Compress-Archive -Path $portableStageDir -DestinationPath $portableZip -CompressionLevel Optimal
        }
        finally {
            if (Test-Path $portableStageRoot) { Remove-Item -Path $portableStageRoot -Recurse -Force }
        }
        if (!(Test-Path $portableZip)) { throw "Missing portable ZIP: $portableZip" }
        $zipSizeMb = (Get-Item $portableZip).Length / 1MB
        $zipHash = (Get-FileHash -Path $portableZip -Algorithm SHA256).Hash.ToLowerInvariant()
        Set-Content -Path "$portableZip.sha256" -Value "$zipHash  $portableName" -NoNewline -Encoding ascii
        Write-Host ("Portable:  {0} ({1:N1} MB)" -f $portableZip, $zipSizeMb)
        Write-Host "SHA-256:   $zipHash"

        # 2. Inno Setup installer (isolated AppId & install folder)
        $isccCommand = Get-Command iscc -ErrorAction SilentlyContinue
        $iscc = if ($isccCommand) { $isccCommand.Source } else { $null }
        if (-not $iscc) {
            $candidate = Join-Path ${env:ProgramFiles(x86)} 'Inno Setup 6\ISCC.exe'
            if (Test-Path $candidate) { $iscc = $candidate }
        }
        if (-not $iscc) { throw 'Inno Setup 6 (ISCC.exe) not found. Please install Inno Setup 6 first.' }

        & $iscc "/DAppVersion=$version" "/DSourceDir=$out" "/DOutputDir=$dist" 'GitX.Windows/installer.iss'
        if ($LASTEXITCODE -ne 0) { throw 'Inno Setup packaging failed' }

        $installerName = "GitX-Custom-v$version-Windows-x64.exe"
        $installer = Join-Path $dist $installerName
        if (!(Test-Path $installer)) { throw "Missing installer: $installer" }
        $exeSizeMb = (Get-Item $installer).Length / 1MB
        $hash = (Get-FileHash -Path $installer -Algorithm SHA256).Hash.ToLowerInvariant()
        Set-Content -Path "$installer.sha256" -Value "$hash  $installerName" -NoNewline -Encoding ascii
        Write-Host ("Installer: {0} ({1:N1} MB)" -f $installer, $exeSizeMb)
        Write-Host "SHA-256:   $hash"
    }
    else {
        Write-Host "Development build: $out/GitX.exe"
    }
}
finally { Pop-Location }
