# Собирает программу и установщик: build\TopicShelf-Setup.exe.
# Нужны .NET SDK 10, Inno Setup 6 и native\win-x64\tdjson.dll, см. native\README.md.
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot
$app = Join-Path $root 'build\app'

if (-not (Test-Path (Join-Path $root 'native\win-x64\tdjson.dll'))) { throw 'Нет библиотеки Telegram. Как её получить, написано в native\README.md.' }
if (Test-Path $app) { Remove-Item $app -Recurse -Force }

dotnet publish (Join-Path $root 'src\TopicShelf') -c Release -r win-x64 --self-contained -p:PublishReadyToRun=true -o $app -nologo
if ($LASTEXITCODE -ne 0) { throw 'Программа не собралась.' }
Copy-Item (Join-Path $root 'licenses') (Join-Path $app 'licenses') -Recurse
Copy-Item (Join-Path $root 'LICENSE') (Join-Path $app 'licenses\TopicShelf.txt')

$compiler = 'HKCU:', 'HKLM:' | ForEach-Object { "$_\Software\Microsoft\Windows\CurrentVersion\Uninstall\Inno Setup 6_is1", "$_\Software\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall\Inno Setup 6_is1" } |
    Where-Object { Test-Path $_ } | ForEach-Object { Join-Path (Get-ItemProperty $_).InstallLocation 'ISCC.exe' } | Select-Object -First 1
if (-not $compiler) { throw 'Не найден Inno Setup 6: https://jrsoftware.org/isdl.php' }
$version = (Get-Item (Join-Path $app 'TopicShelf.exe')).VersionInfo.FileVersion -replace '\.0$'
& $compiler /Qp "/DVersion=$version" (Join-Path $PSScriptRoot 'setup.iss')
if ($LASTEXITCODE -ne 0) { throw 'Установщик не собрался.' }
Get-Item (Join-Path $root 'build\TopicShelf-Setup.exe')
