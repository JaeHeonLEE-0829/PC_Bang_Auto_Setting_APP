param([switch]$SkipTests, [string]$ArtifactsDirectory = 'artifacts')
$ErrorActionPreference = 'Stop'
$taskRoot = $PSScriptRoot
$artifactBase = [IO.Path]::GetFullPath((Join-Path $taskRoot 'artifacts'))
$taskArtifacts = [IO.Path]::GetFullPath((Join-Path $taskRoot $ArtifactsDirectory))
if ($taskArtifacts -ne $artifactBase -and -not $taskArtifacts.StartsWith($artifactBase + [IO.Path]::DirectorySeparatorChar, [StringComparison]::OrdinalIgnoreCase)) {
    throw 'ArtifactsDirectory must be artifacts or a child folder of artifacts.'
}
$taskPublish = Join-Path $taskArtifacts 'publish'
$taskDotnet = Join-Path $taskRoot '.tools\dotnet\dotnet.exe'
if (-not (Test-Path -LiteralPath $taskDotnet)) {
    $systemDotnet = Get-Command dotnet -ErrorAction SilentlyContinue
    if ($systemDotnet -and (& $systemDotnet.Source --list-sdks | Select-String '^10\.')) {
        $taskDotnet = $systemDotnet.Source
    } else {
        $toolDirectory = Join-Path $taskRoot '.tools'
        New-Item -ItemType Directory -Force -Path $toolDirectory | Out-Null
        $installer = Join-Path $toolDirectory 'dotnet-install.ps1'
        Invoke-WebRequest 'https://dot.net/v1/dotnet-install.ps1' -OutFile $installer
        & $installer -Channel '10.0' -InstallDir (Join-Path $toolDirectory 'dotnet') -NoPath
        if ($LASTEXITCODE -ne 0) { throw '.NET SDK installation failed.' }
    }
}
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
Push-Location $taskRoot
try {
    New-Item -ItemType Directory -Force -Path $taskArtifacts | Out-Null
    & $taskDotnet build 'PCBangSetup.slnx' -c Release --nologo
    if ($LASTEXITCODE -ne 0) { throw 'Build failed.' }
    if (-not $SkipTests) {
        & (Join-Path $taskRoot 'tests\PCBangSetup.Tests\bin\Release\net10.0-windows\win-x64\PCBangSetup.Tests.exe') | Tee-Object -FilePath (Join-Path $taskArtifacts 'test-results.txt')
        if ($LASTEXITCODE -ne 0) { throw 'Tests failed.' }
    }
    & $taskDotnet publish 'src\PCBangSetup.App\PCBangSetup.App.csproj' -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -o $taskPublish --nologo
    if ($LASTEXITCODE -ne 0) { throw 'Publish failed.' }
    Copy-Item -LiteralPath (Join-Path $taskRoot 'README.md') -Destination (Join-Path $taskPublish '사용안내.md') -Force
    $releaseHash = Get-FileHash -LiteralPath (Join-Path $taskPublish 'PCBangSetup.exe') -Algorithm SHA256
    ($releaseHash.Hash.ToLowerInvariant() + '  PCBangSetup.exe') | Set-Content -LiteralPath (Join-Path $taskPublish 'SHA256SUMS.txt') -Encoding utf8
    $releaseFiles = @('PCBangSetup.exe', '사용안내.md', 'SHA256SUMS.txt') | ForEach-Object { Join-Path $taskPublish $_ }
    Compress-Archive -LiteralPath $releaseFiles -DestinationPath (Join-Path $taskArtifacts 'PCBangSetup-win-x64.zip') -Force
    $releaseHash | Format-List
} finally { Pop-Location }
