[CmdletBinding()]
param(
    [Parameter(Mandatory)][ValidateSet('win-x64', 'win-arm64', 'linux-x64', 'linux-arm64', 'osx-x64', 'osx-arm64')][string]$Rid,
    [string]$Version = '0.1.0',
    [string]$Output = 'artifacts',
    [switch]$SkipPublish
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
if ($Version -notmatch '^\d+\.\d+\.\d+([-.][A-Za-z0-9.-]+)?$') { throw 'Version must be a semantic version without a v prefix.' }
$repo = Split-Path $PSScriptRoot -Parent
$outputRoot = [IO.Path]::GetFullPath($Output, $repo)
$publish = Join-Path $outputRoot "publish/$Rid"
$stage = Join-Path $outputRoot "stage/PiWeft-$Version-$Rid"
if (Test-Path $stage) { throw "Staging directory already exists: $stage. Choose a fresh Output directory." }

function Invoke-Dotnet([string[]]$Arguments) {
    & dotnet @Arguments
    if ($LASTEXITCODE -ne 0) { throw "dotnet failed with exit code $LASTEXITCODE" }
}

if (-not $SkipPublish) {
    foreach ($project in 'PiWeft.Cli', 'PiWeft.Desktop') {
        Invoke-Dotnet @('publish', (Join-Path $repo "src/$project/$project.csproj"), '-c', 'Release', '-r', $Rid,
            '--self-contained', 'true', '-p:PublishAot=true', "-p:Version=$Version", '-o', (Join-Path $publish $project))
    }
}

New-Item -ItemType Directory -Path $stage -Force | Out-Null
$extension = if ($Rid.StartsWith('win-')) { '.exe' } else { '' }
foreach ($item in @(@('PiWeft.Cli', "pi$extension"), @('PiWeft.Desktop', "PiWeft$extension"))) {
    $source = Join-Path $publish "$($item[0])/$($item[1])"
    if (-not (Test-Path $source)) { throw "Missing published binary: $source" }
    Copy-Item $source $stage
}
New-Item -ItemType Directory -Path (Join-Path $stage 'licenses') | Out-Null
Get-ChildItem (Join-Path $repo 'src/PiWeft.Desktop/Resources') -Recurse -Filter 'LICENSE-*.txt' | Copy-Item -Destination (Join-Path $stage 'licenses')
Copy-Item (Join-Path $repo 'README.md') $stage

if ($Rid.StartsWith('osx-')) {
    $bundle = Join-Path $stage 'PiWeft Desktop.app/Contents'
    $macos = Join-Path $bundle 'MacOS'
    $resources = Join-Path $bundle 'Resources'
    New-Item -ItemType Directory -Path $macos -Force | Out-Null
    New-Item -ItemType Directory -Path $resources -Force | Out-Null
    Move-Item (Join-Path $stage 'PiWeft') (Join-Path $macos 'PiWeft')
    # MiniPty 从可执行文件同目录 dladdr 找 spawn helper，不在包内会直接 PTY spawn failed (errno 2)。
    $ptyHelper = Join-Path $stage 'minipty_spawn_helper'
    if (-not (Test-Path $ptyHelper)) { throw "Missing published macOS PTY helper: $ptyHelper" }
    Move-Item $ptyHelper (Join-Path $macos 'minipty_spawn_helper')

    # .icns 只在 macOS 上能生成（iconutil），所以不进仓库：用 sips 从 1024 缩放拼出 iconset。
    # macOS 图标按 Big Sur 规范留透明边距（主体 824/1024 居中），不能用满画布的 Windows 源。
    $iconset = Join-Path $stage 'PiWeft.iconset'
    New-Item -ItemType Directory -Path $iconset -Force | Out-Null
    $iconFiles = @{
        'icon_16x16.png' = 16; 'icon_16x16@2x.png' = 32;
        'icon_32x32.png' = 32; 'icon_32x32@2x.png' = 64;
        'icon_128x128.png' = 128; 'icon_128x128@2x.png' = 256;
        'icon_256x256.png' = 256; 'icon_256x256@2x.png' = 512;
        'icon_512x512.png' = 512; 'icon_512x512@2x.png' = 1024
    }
    $iconSource = Join-Path $repo 'src/PiWeft.Desktop/Resources/appicon/png/piweft-mac-1024.png'
    foreach ($name in $iconFiles.Keys) {
        & sips -z $iconFiles[$name] $iconFiles[$name] $iconSource --out (Join-Path $iconset $name) | Out-Null
        if ($LASTEXITCODE -ne 0) { throw "sips failed for $name" }
    }
    & iconutil -c icns $iconset -o (Join-Path $resources 'PiWeft.icns')
    if ($LASTEXITCODE -ne 0) { throw 'iconutil failed' }
    Remove-Item -Recurse -Force $iconset
    $bundleVersion = ($Version -split '[-+]')[0]
    $plist = @"
<?xml version="1.0" encoding="UTF-8"?>
<!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
<plist version="1.0"><dict>
<key>CFBundleIdentifier</key><string>com.mystivaid.piweft</string>
<key>CFBundleName</key><string>PiWeft Desktop</string>
<key>CFBundleDisplayName</key><string>PiWeft Desktop</string>
<key>CFBundleExecutable</key><string>PiWeft</string>
<key>CFBundleIconFile</key><string>PiWeft</string>
<key>CFBundlePackageType</key><string>APPL</string>
<key>CFBundleVersion</key><string>$bundleVersion</string>
<key>CFBundleShortVersionString</key><string>$bundleVersion</string>
<key>LSMinimumSystemVersion</key><string>12.0</string>
<key>NSHighResolutionCapable</key><true/>
</dict></plist>
"@
    [IO.File]::WriteAllText((Join-Path $bundle 'Info.plist'), $plist, [Text.UTF8Encoding]::new($false))
    & chmod +x (Join-Path $macos 'PiWeft') (Join-Path $macos 'minipty_spawn_helper') (Join-Path $stage 'pi')
    if ($LASTEXITCODE -ne 0) { throw 'chmod failed' }
    & codesign --force --deep --sign - (Join-Path $stage 'PiWeft Desktop.app')
    if ($LASTEXITCODE -ne 0) { throw 'codesign failed' }
} elseif ($Rid.StartsWith('linux-')) {
    & chmod +x (Join-Path $stage 'pi') (Join-Path $stage 'PiWeft')
    if ($LASTEXITCODE -ne 0) { throw 'chmod failed' }
}

$packageRoot = Join-Path $outputRoot 'packages'
New-Item -ItemType Directory -Path $packageRoot -Force | Out-Null
$name = Split-Path $stage -Leaf
if ($Rid.StartsWith('win-')) {
    $archive = Join-Path $packageRoot "$name.zip"
    Compress-Archive -Path $stage -DestinationPath $archive
} else {
    $archive = Join-Path $packageRoot "$name.tar.gz"
    & tar -czf $archive -C (Split-Path $stage -Parent) $name
    if ($LASTEXITCODE -ne 0) { throw 'tar failed' }
}
$hash = (Get-FileHash $archive -Algorithm SHA256).Hash.ToLowerInvariant()
[IO.File]::WriteAllText("$archive.sha256", "$hash  $(Split-Path $archive -Leaf)`n", [Text.UTF8Encoding]::new($false))
Write-Host "Package: $archive"
