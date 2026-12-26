# Собирает tdjson.dll, официальную библиотеку Telegram, из исходников. В первый раз это около получаса.
#
# Нужны Git, Visual Studio 2022 или её Build Tools с C++ и CMake, а также gperf:
# http://gnuwin32.sourceforge.net/packages/gperf.htm
#
# Папка для сборки по умолчанию C:\tdlib. Её путь попадает в готовый файл, поэтому не выбирайте папку со своим именем.
param(
    [string]$Folder = 'C:\tdlib',
    [string]$Gperf = 'gperf.exe'
)
$ErrorActionPreference = 'Stop'
$tdlib = '61f2c63ee8aa0020f00d1d937b3eefb47a466767' # 1.8.73
$vcpkg = '41536654189961b6bf8ff603207f7efc2cf98ca3' # OpenSSL 3.5.10 и zlib 1.4
$triplets = Join-Path $PSScriptRoot 'triplets'

function Invoke-Tool([string]$tool) {
    & $tool @args
    if ($LASTEXITCODE -ne 0) { throw "$tool закончился с ошибкой $LASTEXITCODE" }
}

function Get-Source([string]$address, [string]$commit, [string]$place) {
    if (Test-Path $place) { return }
    Invoke-Tool git clone --filter=blob:none --no-checkout $address $place
    Invoke-Tool git -C $place checkout $commit
}

function Get-Slashed([string]$path) { $path.TrimEnd('\') -replace '\\', '/' }

$gperfPath = (Get-Command $Gperf -ErrorAction SilentlyContinue).Source
if (-not $gperfPath) { throw 'Не найден gperf.exe. Укажите путь к нему: build.ps1 -Gperf путь' }
$studio = & "${env:ProgramFiles(x86)}\Microsoft Visual Studio\Installer\vswhere.exe" -version '[17.0,18.0)' -latest -products * -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath
if (-not $studio) { throw 'Не найдена Visual Studio 2022 с инструментами C++.' }

if (-not (Test-Path $Folder)) { New-Item -ItemType Directory $Folder | Out-Null }
Get-Source https://github.com/tdlib/td.git $tdlib (Join-Path $Folder 'td')
Get-Source https://github.com/microsoft/vcpkg.git $vcpkg (Join-Path $Folder 'vcpkg')

$manager = Join-Path $Folder 'vcpkg\vcpkg.exe'
if (-not (Test-Path $manager)) { Invoke-Tool (Join-Path $Folder 'vcpkg\bootstrap-vcpkg.bat') -disableMetrics }
$env:VCPKG_VISUAL_STUDIO_PATH = $studio
Invoke-Tool $manager install zlib openssl --triplet x64-static --host-triplet x64-static "--overlay-triplets=$triplets"

# Инструменты C++ видны только после сценария самой Visual Studio.
cmd /c "`"$studio\VC\Auxiliary\Build\vcvars64.bat`" >nul && set" | ForEach-Object {
    if ($_ -match '^([^=]+)=(.*)$') { Set-Item -LiteralPath "env:$($Matches[1])" -Value $Matches[2] }
}
$build = Join-Path $Folder 'build'
Invoke-Tool cmake -G Ninja -S (Join-Path $Folder 'td') -B $build -DCMAKE_BUILD_TYPE=Release `
    "-DCMAKE_TOOLCHAIN_FILE=$(Get-Slashed $Folder)/vcpkg/scripts/buildsystems/vcpkg.cmake" `
    -DVCPKG_TARGET_TRIPLET=x64-static "-DVCPKG_OVERLAY_TRIPLETS=$(Get-Slashed $triplets)" `
    -DCMAKE_POLICY_DEFAULT_CMP0091=NEW -DCMAKE_MSVC_RUNTIME_LIBRARY=MultiThreaded `
    '-DCMAKE_CXX_FLAGS=/EHsc /Gy /Gw' "-DGPERF_EXECUTABLE=$(Get-Slashed $gperfPath)"
Invoke-Tool cmake --build $build --target tdjson

$ready = New-Item -ItemType Directory -Force (Join-Path $PSScriptRoot 'win-x64')
Copy-Item (Join-Path $build 'tdjson.dll') $ready
Get-Item (Join-Path $ready 'tdjson.dll')
