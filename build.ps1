#Requires -Version 5.1
[CmdletBinding()]
param(
    [string]$OutputDirectory = (Join-Path $PSScriptRoot 'dist\win-x64'),
    [string]$Dotnet = 'dotnet'
)

$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
$output = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($OutputDirectory)
if (Test-Path -LiteralPath $output) {
    throw "Output already exists: $output. Choose a new -OutputDirectory."
}
$dotnetExe = (Get-Command -Name $Dotnet -CommandType Application -ErrorAction Stop).Source
$ffmpegVersion = '8.1.1'
$ffmpegUrl = "https://github.com/GyanD/codexffmpeg/releases/download/$ffmpegVersion/ffmpeg-$ffmpegVersion-essentials_build.zip"
$ffmpegSha256 = '6F58CE889F59C311410F7D2B18895B33C03456463486F3B1EBC93D97A0F54541'
$parent = Split-Path -Parent $output
$null = New-Item -ItemType Directory -Force -Path $parent
$stage = Join-Path $parent ('.build-' + [Guid]::NewGuid().ToString('N'))
$publish = Join-Path $stage 'app'
$null = New-Item -ItemType Directory -Path $stage
try {
    $zip = Join-Path $stage 'ffmpeg.zip'
    Invoke-WebRequest -UseBasicParsing -Uri $ffmpegUrl -OutFile $zip
    if ((Get-FileHash -LiteralPath $zip -Algorithm SHA256).Hash -ne $ffmpegSha256) {
        throw 'FFmpeg archive failed SHA-256 verification; nothing was published.'
    }
    Expand-Archive -LiteralPath $zip -DestinationPath $stage
    $ffmpeg = Join-Path $stage "ffmpeg-$ffmpegVersion-essentials_build"

    Push-Location (Join-Path $PSScriptRoot 'src')
    try {
        & $dotnetExe publish SinansVideoEncoder.csproj -c Release -o $publish --nologo
        if ($LASTEXITCODE -ne 0) { throw "dotnet publish exited with code $LASTEXITCODE." }
    } finally { Pop-Location }

    $tools = Join-Path $publish 'tools\ffmpeg'
    $null = New-Item -ItemType Directory -Path $tools
    foreach ($file in 'bin\ffmpeg.exe', 'bin\ffprobe.exe', 'LICENSE', 'README.txt') {
        Copy-Item -LiteralPath (Join-Path $ffmpeg $file) -Destination $tools
    }
    [IO.Directory]::Move($publish, $output)
    Write-Output "Built $(Join-Path $output 'SinansVideoEncoder.exe')"
} finally {
    Remove-Item -LiteralPath $stage -Recurse -Force
}
