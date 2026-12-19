param(
    [Parameter(Mandatory = $true)][string]$RepoName,
    [Parameter(Mandatory = $true)][string]$Title,
    [int]$PerRow = 4,
    [int]$Width = 180
)

$ErrorActionPreference = "Stop"

$tok = [System.Environment]::GetEnvironmentVariable("GH_TOKEN", "User")
if ([string]::IsNullOrWhiteSpace($tok)) { $tok = $env:GH_TOKEN }
if ([string]::IsNullOrWhiteSpace($tok)) { $tok = [System.Environment]::GetEnvironmentVariable("GITHUB_TOKEN", "User") }
if ([string]::IsNullOrWhiteSpace($tok)) { $tok = $env:GITHUB_TOKEN }
if ([string]::IsNullOrWhiteSpace($tok)) {
    throw "GitHub PAT not found in GH_TOKEN or GITHUB_TOKEN."
}

$org = "Golem-and-Kiln"
$apiUrl = "https://api.github.com/repos/$org/.github/contents/profile/README.md"
$hdrs = @{
    Authorization = "Bearer $tok"
    Accept        = "application/vnd.github+json"
    "User-Agent"  = "KilnOrgShowcase/1.0"
}

$fileResp = Invoke-RestMethod -Uri $apiUrl -Headers $hdrs -Method GET
$sha = [string]$fileResp.sha
$readme = [Text.Encoding]::UTF8.GetString([Convert]::FromBase64String(($fileResp.content -replace '\s', '')))

$startMarker = "<!-- FINISHED_GAMES_START -->"
$endMarker = "<!-- FINISHED_GAMES_END -->"

if (-not $readme.Contains($startMarker) -or -not $readme.Contains($endMarker)) {
    throw "Org profile README is missing $startMarker / $endMarker markers."
}

$startIdx = $readme.IndexOf($startMarker)
$endIdx = $readme.IndexOf($endMarker)
if ($endIdx -le $startIdx) {
    throw "Invalid marker order in org profile README."
}

$innerStart = $startIdx + $startMarker.Length
$inner = $readme.Substring($innerStart, $endIdx - $innerStart)

# Parse existing cover link entries in display order
$entries = @()
$entryRegex = [regex]'<a\s+href="https://github\.com/[^/]+/([^"]+)"\s*>\s*<img\s+src="([^"]+)"\s+alt="([^"]*)"(?:\s+width="\d+")?\s*/>\s*</a>'
foreach ($m in $entryRegex.Matches($inner)) {
    $entries += [pscustomobject]@{
        RepoName = $m.Groups[1].Value
        ImgUrl   = $m.Groups[2].Value
        Alt      = $m.Groups[3].Value
    }
}

$safeTitle = $Title.Replace('&', '&amp;').Replace('"', '&quot;')
$newImgUrl = "https://raw.githubusercontent.com/$org/$RepoName/main/.github/cover.jpg"

$existingIdx = -1
for ($i = 0; $i -lt $entries.Count; $i++) {
    if ($entries[$i].RepoName.Equals($RepoName, [System.StringComparison]::OrdinalIgnoreCase)) {
        $existingIdx = $i
        break
    }
}

if ($existingIdx -ge 0) {
    $entries[$existingIdx].RepoName = $RepoName
    $entries[$existingIdx].ImgUrl = $newImgUrl
    $entries[$existingIdx].Alt = $safeTitle
} else {
    # New Finished games always go at the FRONT of the list
    $newItem = [pscustomobject]@{
        RepoName = $RepoName
        ImgUrl   = $newImgUrl
        Alt      = $safeTitle
    }
    $entries = @($newItem) + $entries
}

# Chunk into centered rows of $PerRow covers
$rowLines = @()
for ($i = 0; $i -lt $entries.Count; $i += $PerRow) {
    $end = [Math]::Min($i + $PerRow - 1, $entries.Count - 1)
    $slice = @()
    for ($j = $i; $j -le $end; $j++) {
        $e = $entries[$j]
        $slice += "<a href=`"https://github.com/$org/$($e.RepoName)`"><img src=`"$($e.ImgUrl)`" alt=`"$($e.Alt)`" width=`"$Width`" /></a>"
    }
    $rowLines += "    <p>`n      " + ($slice -join "&nbsp;&nbsp;") + "`n    </p>"
}

$newInner = "`n" + ($rowLines -join "`n") + "`n    "
$updatedReadme = $readme.Substring(0, $innerStart) + $newInner + $readme.Substring($endIdx)

if ($updatedReadme -eq $readme) {
    Write-Host "Org showcase already up to date for $RepoName."
    return
}

$b64Content = [Convert]::ToBase64String([Text.Encoding]::UTF8.GetBytes($updatedReadme))
$commitMsg = if ($existingIdx -ge 0) {
    "Refresh Finished PC Ports cover for $RepoName"
} else {
    "Add $RepoName to Finished PC Ports showcase"
}
$body = @{
    message = $commitMsg
    content = $b64Content
    sha     = $sha
    branch  = "main"
} | ConvertTo-Json -Compress

$putResp = Invoke-RestMethod -Uri $apiUrl -Headers $hdrs -Method PUT -ContentType "application/json" -Body $body
$newSha = ([string]$putResp.commit.sha).Substring(0, 7)
Write-Host "ORG_SHOWCASE_UPDATED: $org/.github -> $newSha ($commitMsg, total=$($entries.Count))"
