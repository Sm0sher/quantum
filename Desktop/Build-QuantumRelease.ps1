param([string]$Output = (Join-Path $PSScriptRoot 'publish'))

$ErrorActionPreference = 'Stop'
if (!(Test-Path -LiteralPath (Join-Path $PSScriptRoot 'obj/TelegramCore/RiftlineTelegramCore.exe'))) {
    & (Join-Path $PSScriptRoot 'Build-TelegramCore.ps1')
}
$project = Join-Path $PSScriptRoot 'ZapretDesktop.csproj'
dotnet publish $project -c Release -r win-x64 --self-contained -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:DebugType=none -o $Output
if ($LASTEXITCODE) { throw 'Quantum publish failed.' }

$binary = Get-Item -LiteralPath (Join-Path $Output 'Quantum.exe')
$info = $binary.VersionInfo
$version = '{0}.{1}.{2}' -f $info.FileMajorPart, $info.FileMinorPart, $info.FileBuildPart
[ordered]@{
    version = $version
    size = $binary.Length
    sha256 = (Get-FileHash -LiteralPath $binary.FullName -Algorithm SHA256).Hash.ToLowerInvariant()
} | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $Output 'quantum-update.json') -Encoding utf8NoBOM
