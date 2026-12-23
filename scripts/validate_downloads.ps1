#requires -Version 7.0
param([string]$Json)

$ErrorActionPreference = "Stop"
if ([string]::IsNullOrWhiteSpace($Json)) {
    throw "DOWNLOADS_JSON is empty."
}
try {
    $data = ConvertFrom-Json -InputObject $Json -NoEnumerate
} catch {
    throw "DOWNLOADS_JSON is invalid JSON."
}
if ($data -isnot [pscustomobject]) {
    throw "DOWNLOADS_JSON must be a JSON object."
}
foreach ($field in 'releaseTag', 'offlineZipName', 'offlineSha256', 'offlineDirectUrl') {
    if ($data.$field -isnot [string] -or [string]::IsNullOrWhiteSpace($data.$field)) {
        throw "Expected a non-empty string for $field."
    }
}
if ($data.releaseTag -cnotmatch '^v\d+\.\d+(\.\d+)?$') {
    throw "Invalid releaseTag in DOWNLOADS_JSON."
}
$version = $data.releaseTag.Substring(1)
if ($data.offlineZipName -cne "HaloCreek-$version-win-x64-offline.zip") {
    throw "offlineZipName does not match releaseTag."
}
if ($data.offlineSha256 -notmatch '^[a-f0-9]{64}$') {
    throw "Invalid offlineSha256."
}
$url = $data.offlineDirectUrl -as [uri]
if (!$url.IsAbsoluteUri -or $url.Scheme -ne 'https' -or !$url.Host) {
    throw "Expected an HTTPS offlineDirectUrl."
}
