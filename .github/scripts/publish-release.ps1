param([switch]$PrepareOnly)
$ErrorActionPreference = 'Stop'
$releaseRoot = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../..'))
[xml]$project = Get-Content -LiteralPath (Join-Path $releaseRoot 'src/PCBangSetup.App/PCBangSetup.App.csproj') -Raw
$version = [string]$project.Project.PropertyGroup.Version
if ($version -notmatch '^\d+\.\d+\.\d+$') { throw 'Invalid release version.' }
$tag = "v$version"
$notesPath = Join-Path $releaseRoot "releases/$version.md"
if (-not (Test-Path -LiteralPath $notesPath -PathType Leaf)) { throw 'Release notes are required.' }
$testPath = Join-Path $releaseRoot 'artifacts/test-results.txt'
$testResult = Get-Content -LiteralPath $testPath | Select-Object -Last 1
if ($testResult -notmatch '^RESULT (\d+)/(\d+) passed$' -or $Matches[1] -ne $Matches[2]) {
    throw 'A fully passing automated test result is required.'
}
$exePath = Join-Path $releaseRoot 'artifacts/publish/PCBangSetup.exe'
if ((Get-Item -LiteralPath $exePath).VersionInfo.ProductVersion -notmatch ('^' + [regex]::Escape($version) + '(\+|$)')) {
    throw 'Executable version does not match the project.'
}
$staging = Join-Path $releaseRoot 'artifacts/release'
New-Item -ItemType Directory -Path $staging -Force | Out-Null
$zipName = "PCBangSetup-$version-win-x64.zip"
Copy-Item -LiteralPath $exePath -Destination (Join-Path $staging 'PCBangSetup.exe') -Force
Copy-Item -LiteralPath (Join-Path $releaseRoot 'artifacts/PCBangSetup-win-x64.zip') -Destination (Join-Path $staging $zipName) -Force
Copy-Item -LiteralPath $testPath -Destination (Join-Path $staging 'test-results.txt') -Force
$archive = [IO.Compression.ZipFile]::OpenRead((Join-Path $staging $zipName))
try {
    $entries = @($archive.Entries.FullName | Sort-Object)
    $expected = @('PCBangSetup.exe', 'SHA256SUMS.txt', '사용안내.md') | Sort-Object
    if (Compare-Object $entries $expected) { throw 'Unexpected files in the download ZIP.' }
    $entryStream = $archive.GetEntry('PCBangSetup.exe').Open()
    try {
        $sha = [Security.Cryptography.SHA256]::Create()
        try { $insideHash = [Convert]::ToHexString($sha.ComputeHash($entryStream)).ToLowerInvariant() }
        finally { $sha.Dispose() }
    } finally { $entryStream.Dispose() }
    if ($insideHash -ne (Get-FileHash -LiteralPath $exePath -Algorithm SHA256).Hash.ToLowerInvariant()) {
        throw 'The ZIP contains a different executable.'
    }
} finally { $archive.Dispose() }
$assetNames = @('PCBangSetup.exe', $zipName, 'test-results.txt')
$checksums = foreach ($assetName in $assetNames) {
    $hash = (Get-FileHash -LiteralPath (Join-Path $staging $assetName) -Algorithm SHA256).Hash.ToLowerInvariant()
    "$hash  $assetName"
}
$checksums | Set-Content -LiteralPath (Join-Path $staging 'SHA256SUMS.txt') -Encoding utf8NoBOM
$assetNames += 'SHA256SUMS.txt'
Write-Host "Prepared $tag; $testResult; $($assetNames.Count) verified assets."
if ($PrepareOnly) { return }
if (-not $env:GH_TOKEN -or -not $env:GITHUB_REPOSITORY -or -not $env:GITHUB_SHA) {
    throw 'Publishing requires the GitHub Actions repository context and token.'
}
$api = "https://api.github.com/repos/$env:GITHUB_REPOSITORY"
$headers = @{ Authorization = "Bearer $env:GH_TOKEN"; Accept = 'application/vnd.github+json'; 'X-GitHub-Api-Version' = '2026-03-10' }
$existing = Invoke-WebRequest -Uri "$api/releases/tags/$tag" -Headers $headers -SkipHttpErrorCheck
if ($existing.StatusCode -eq 200) {
    $release = $existing.Content | ConvertFrom-Json
    if (-not $release.draft) { Write-Host "Already published: $($release.html_url)"; return }
    if ($release.target_commitish -ne $env:GITHUB_SHA) { throw 'An existing draft targets different source; refusing to replace it.' }
} elseif ($existing.StatusCode -eq 404) {
    $body = Get-Content -LiteralPath $notesPath -Raw
    $body += "`n`n빌드 소스: ``$env:GITHUB_SHA``. 자동 테스트: $testResult.`n"
    $payload = @{ tag_name = $tag; target_commitish = $env:GITHUB_SHA; name = "피시방 세팅 $version · Windows x64"; body = $body; draft = $true; prerelease = $false } | ConvertTo-Json
    $release = Invoke-RestMethod -Method Post -Uri "$api/releases" -Headers $headers -ContentType 'application/json; charset=utf-8' -Body ([Text.Encoding]::UTF8.GetBytes($payload))
} else { throw "Release lookup failed: HTTP $($existing.StatusCode)." }
$uploadBase = $release.upload_url -replace '\{\?name,label\}$', ''
if (([uri]$uploadBase).Host -ne 'uploads.github.com') { throw 'Unexpected upload host.' }
foreach ($assetName in $assetNames) {
    $assetPath = Join-Path $staging $assetName
    $localHash = (Get-FileHash -LiteralPath $assetPath -Algorithm SHA256).Hash.ToLowerInvariant()
    $asset = @($release.assets | Where-Object name -EQ $assetName)
    if ($asset.Count -gt 1) { throw 'Duplicate release assets.' }
    if ($asset.Count -eq 0) {
        $uploadUrl = "${uploadBase}?name=$([uri]::EscapeDataString($assetName))"
        $asset = Invoke-RestMethod -Method Post -Uri $uploadUrl -Headers $headers -ContentType 'application/octet-stream' -InFile $assetPath
    } else { $asset = $asset[0] }
    if ($asset.state -ne 'uploaded' -or $asset.size -ne (Get-Item -LiteralPath $assetPath).Length -or $asset.digest -ne "sha256:$localHash") {
        throw "Uploaded asset verification failed: $assetName"
    }
    Write-Host "Verified uploaded asset: $assetName ($($asset.size) bytes)."
}
$published = Invoke-RestMethod -Method Patch -Uri "$api/releases/$($release.id)" -Headers $headers -ContentType 'application/json' -Body '{"draft":false,"make_latest":"true"}'
if ($published.draft -or $published.tag_name -ne $tag -or $published.assets.Count -ne $assetNames.Count) {
    throw 'Published release verification failed.'
}
Write-Host "Published: $($published.html_url)"
if ($env:GITHUB_STEP_SUMMARY) {
    "[$tag Windows 다운로드]($($published.html_url))`n`n$testResult`n`nZIP, 실행 파일, SHA-256, 자동 테스트 결과를 업로드하고 크기와 SHA-256을 확인했습니다." | Add-Content -LiteralPath $env:GITHUB_STEP_SUMMARY
}
