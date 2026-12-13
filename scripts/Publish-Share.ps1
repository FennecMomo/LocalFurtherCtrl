# Local verification by default. Use -Publish explicitly for a stable release.
param([switch] $Publish, [switch] $FirstRelease,
    [string] $Client = "$env:USERPROFILE\.codex\skills\fennec-share-upload\scripts\upload.mjs")
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$slug = 'localfurtherctrl'
$site = 'https://share.fennecmomo.top'
$version = ([xml](Get-Content "$root\LocalFurtherCtrl.csproj" -Raw)).Project.PropertyGroup.Version
$dir = Join-Path $root "dist\$version"
$files = [ordered]@{ windows = "$dir\LocalFurtherCtrl.exe"; android = "$dir\LocalFurtherCtrl-$version-android.apk" }
$hash = @{}
foreach ($platform in $files.Keys) {
    $hash[$platform] = (Get-FileHash -LiteralPath $files[$platform]).Hash.ToLowerInvariant()
    Write-Host "$platform $version $($hash[$platform])"
}

# Check the actual Windows update verifier and both initial distribution formats.
$dll = "$root\bin\Release\net8.0-windows\win-x64\LocalFurtherCtrl.dll"
$verify = [Reflection.Assembly]::LoadFrom($dll).GetType('LocalFurtherCtrl.WindowsUpdate').GetMethod(
    'Verify', [Reflection.BindingFlags]'NonPublic,Static')
$verify.Invoke($null, @($files.windows, $version))
$zip = [IO.Compression.ZipFile]::OpenRead("$dir\LocalFurtherCtrl-win-x64.zip")
try {
    $entry = $zip.GetEntry('LocalFurtherCtrl.exe').Open()
    try {
        if ([Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($entry)) -ne $hash.windows) {
            throw 'ZIP and Windows update do not match.'
        }
    } finally { $entry.Dispose() }
} finally { $zip.Dispose() }

$sdk = if ($env:ANDROID_HOME) { $env:ANDROID_HOME } else { "$env:LOCALAPPDATA\Android\Sdk" }
$tools = Get-ChildItem "$sdk\build-tools" -Directory | Where-Object { $_.Name -match '^\d+\.\d+\.\d+$' } |
    Sort-Object { [Version]$_.Name } -Descending | Select-Object -First 1
$cert = & "$tools\apksigner.bat" verify --print-certs $files.android
if ($LASTEXITCODE -or !($cert -match 'certificate SHA-256 digest: 5e585465e6de83fccb6afc810eda2949250aa5b49e84e8d24902d0e2861526fb$')) {
    throw 'Unexpected APK signer.'
}
$info = & "$tools\aapt.exe" dump badging $files.android
if ($LASTEXITCODE -or !$info[0].StartsWith("package: name='top.fennecmomo.localfurtherctrl' ") -or
    !$info[0].Contains("versionName='$version'")) { throw 'Wrong Android package or version.' }
if (!$Publish) { Write-Host 'Local checks passed. No upload requested.'; return }

$env:FENNEC_BASE_URL = $site
if (!$env:FENNEC_TOKEN_FILE -or !(Test-Path -LiteralPath $env:FENNEC_TOKEN_FILE -PathType Leaf)) {
    throw 'Set FENNEC_TOKEN_FILE to the local publisher token file.'
}
function Invoke-Publisher {
    $output = & node $Client @args
    $code = $LASTEXITCODE
    $data = $output | ConvertFrom-Json
    if ($code -ne 0) {
        if ($args[0] -eq 'get' -and $data.error.code -eq 'project_not_found') { return $null }
        throw "Share $($args[0]) failed ($($data.error.code)). Check project and task status before retrying."
    }
    return $data
}
function Set-ShareProject($Command, $Fields) {
    $temp = [IO.Path]::GetTempFileName()
    try {
        $Fields | ConvertTo-Json | Set-Content -LiteralPath $temp -Encoding utf8NoBOM
        Invoke-Publisher $Command --slug $slug --json $temp | Out-Null
    } finally { Remove-Item -LiteralPath $temp }
}
function Get-StableRelease($Platform) {
    $records = (Invoke-Publisher update-status --slug $slug).releases
    foreach ($r in $records) {
        if ($r.platform -ne $Platform -or $r.channel -ne 'stable') { continue }
        if ([version]$r.version -gt [version]$version) { throw "Newer release already exists for $Platform." }
        if ($r.version -eq $version) {
            if ($r.full.sha256 -ne $hash[$Platform] -or $r.hidden) { throw "Conflicting release for $Platform." }
            return $r
        }
    }
}

$schema = Invoke-Publisher schema
if ($schema.services.patchAlgorithm -ne 'fad1' -or $schema.chunkUploads.kinds -notcontains 'update') {
    throw 'Unsupported update service.'
}
$policy = (Invoke-Publisher capabilities).token
if ((!$policy.allProjects -and $policy.projects -notcontains $slug) -or
    [DateTimeOffset]$policy.expiresAt -le [DateTimeOffset]::UtcNow) { throw 'Project not permitted or token expired.' }
$scopes = @('read','updates')
if ($FirstRelease) {
    $scopes += @('create','metadata')
    foreach ($field in 'title','summary','categories','published') {
        if ($policy.editableFields -notcontains $field) { throw "Missing field permission: $field" }
    }
}
foreach ($scope in $scopes) {
    if ($policy.scopes -notcontains $scope) { throw "Missing permission: $scope" }
}
$project = (Invoke-Publisher get --slug $slug).project
if (!$project -and $FirstRelease) {
    Set-ShareProject create @{
        slug = $slug; title = 'LocalFurtherCtrl'; categories = @('desktop','mobile')
        summary = '使用 Windows 电脑或安卓手机控制同一局域网内的 Windows 电脑。设备自动发现，音视频和控制指令直接传输，无需账号或中转服务器。仅在可信的局域网中使用，Windows 端默认允许同一子网内的设备接入。'
    }
    $project = (Invoke-Publisher get --slug $slug).project
}
if ($project.slug -ne $slug -or $project.title -cne 'LocalFurtherCtrl' -or (!$project.published -and !$FirstRelease)) {
    throw 'Check the project identity and publication status.'
}
foreach ($platform in $files.Keys) {
    $record = Get-StableRelease $platform
    if (!$record) {
        Invoke-Publisher update --slug $slug --file $files[$platform] --platform $platform --channel stable --version $version | Out-Null
        $record = Get-StableRelease $platform
    }
    $deadline = [DateTime]::UtcNow.AddMinutes(10)
    while ($record.state -eq 'building' -and [DateTime]::UtcNow -lt $deadline) {
        Start-Sleep -Seconds 2
        $record = Get-StableRelease $platform
    }
    if ($record.state -ne 'ready') { throw "Check $platform update status before continuing." }
    Write-Host "$platform ready ($($record.deltaStatus))"
}
if (!$project.published -and $FirstRelease) { Set-ShareProject patch @{ published = $true } }
if (!(Invoke-Publisher get --slug $slug).project.published) { throw 'Project is not public.' }
foreach ($platform in $files.Keys) {
    $m = Invoke-RestMethod "$site/api/updates/$slug/$platform/stable/latest.json" -MaximumRedirection 0
    if ($m.project -ne $slug -or $m.platform -ne $platform -or $m.channel -ne 'stable' -or $m.version -ne $version -or
        $m.full.sha256 -ne $hash[$platform] -or $m.full.url -notmatch "^/api/updates/$slug/releases/[\w-]+/full$") {
        throw "Check public $platform manifest."
    }
    $temp = [IO.Path]::GetTempFileName()
    try {
        Invoke-WebRequest "$site$($m.full.url)" -OutFile $temp -MaximumRedirection 0
        if ((Get-FileHash -LiteralPath $temp).Hash -ne $hash[$platform]) { throw "Wrong $platform download." }
        Write-Host "Verified $site$($m.full.url)"
    } finally { Remove-Item -LiteralPath $temp }
}
