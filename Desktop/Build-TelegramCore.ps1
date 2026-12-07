$ErrorActionPreference = 'Stop'
$tgCommit = '3fc8b9ee984fc36f52d59b2323735dc8d681864d'
$tgArchiveSha = '9B4A6D8959AD629EA83F423D6534CF9C8C69ACED826E4F5FD917E4129828CAE0'
$tgBuild = Join-Path ([IO.Path]::GetTempPath()) ('riftline-tg-' + [guid]::NewGuid().ToString('N'))
$tgOutput = Join-Path $PSScriptRoot 'obj/TelegramCore'
New-Item -ItemType Directory -Path $tgBuild | Out-Null
$tgZip = Join-Path $tgBuild 'source.zip'
Invoke-WebRequest -Uri "https://codeload.github.com/Flowseal/tg-ws-proxy/zip/$tgCommit" -OutFile $tgZip
if ((Get-FileHash -LiteralPath $tgZip -Algorithm SHA256).Hash -ne $tgArchiveSha) {
    throw 'TG WS Proxy source archive checksum mismatch.'
}
Expand-Archive -LiteralPath $tgZip -DestinationPath $tgBuild
$tgSource = Join-Path $tgBuild "tg-ws-proxy-$tgCommit"

py -3.14 -m venv (Join-Path $tgBuild 'venv')
if ($LASTEXITCODE) { throw 'Failed to prepare Python 3.14.' }
$tgPython = Join-Path $tgBuild 'venv/Scripts/python.exe'
& $tgPython -m pip install 'pyinstaller==6.21.0' 'cryptography==46.0.5' 'httpx[http2]==0.28.1' 'certifi==2026.1.4'
if ($LASTEXITCODE) { throw 'Failed to install Telegram core build dependencies.' }

$tgArguments = @(
    '-m', 'PyInstaller', '--onefile', '--console', '--noupx', '--name', 'RiftlineTelegramCore',
    '--paths', $tgSource, '--distpath', (Join-Path $tgBuild 'dist'),
    '--workpath', (Join-Path $tgBuild 'work'), '--specpath', $tgBuild,
    (Join-Path $PSScriptRoot 'TelegramCore.py')
)
& $tgPython @tgArguments
if ($LASTEXITCODE) { throw 'Failed to build Telegram core.' }
New-Item -ItemType Directory -Force -Path $tgOutput | Out-Null
Copy-Item -LiteralPath (Join-Path $tgBuild 'dist/RiftlineTelegramCore.exe') -Destination $tgOutput -Force
Copy-Item -LiteralPath (Join-Path $tgSource 'LICENSE') -Destination (Join-Path $tgOutput 'TG-WS-PROXY-LICENSE.txt') -Force
