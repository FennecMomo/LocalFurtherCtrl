param([switch] $NativeOnly, [string] $Output = 'dist', [switch] $SignUpdate)
$ErrorActionPreference = 'Stop'
Push-Location $PSScriptRoot
try {
    $vswhere = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio\Installer\vswhere.exe'
    $vs = & $vswhere -latest -products '*' -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath
    if (!$vs) { throw 'Install the Visual C++ x64 tools and Windows SDK.' }
    $null = New-Item -ItemType Directory -Path obj/native -Force
    & "$vs\Common7\Tools\Launch-VsDevShell.ps1" -Arch amd64 -HostArch amd64 -SkipAutomaticLocation
    cl.exe /nologo /O2 /MT /W4 /EHsc /LD /std:c++17 /Foobj/native/ native/capture.cpp d3d11.lib dxgi.lib user32.lib /link /OUT:obj/native/LfcCapture.dll /IMPLIB:obj/native/capture.lib
    if ($LASTEXITCODE) { throw 'DXGI build failed.' }
    cl.exe /nologo /O2 /MT /W4 /EHsc /LD /std:c++17 /Foobj/native/ native/encode.cpp native/decode.cpp native/upload.cpp d3d11.lib dxgi.lib user32.lib ole32.lib mfplat.lib mfuuid.lib wmcodecdspuuid.lib strmiids.lib /link /OUT:obj/native/LfcVideo.dll /IMPLIB:obj/native/video.lib
    if ($LASTEXITCODE) { throw 'Media Foundation build failed.' }
    cl.exe /nologo /O2 /MT /W4 /EHsc /LD /std:c++17 /Foobj/native/ native/shell.cpp user32.lib shell32.lib ole32.lib oleaut32.lib uuid.lib /link /OUT:obj/native/LfcShell.dll /IMPLIB:obj/native/shell.lib
    if ($LASTEXITCODE) { throw 'Explorer integration build failed.' }
    cl.exe /nologo /O2 /MT /W4 /EHsc /LD /std:c++17 /Foobj/native/ native/sound.cpp ole32.lib /link /OUT:obj/native/LfcSound.dll /IMPLIB:obj/native/sound.lib
    if ($LASTEXITCODE) { throw 'WASAPI build failed.' }
    if ($NativeOnly) { return }
    dotnet publish LocalFurtherCtrl.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true -p:NuGetAudit=false -p:DebugType=None -o $Output
    if ($LASTEXITCODE) { throw 'Publish failed.' }
    if ($SignUpdate) { & "$PSScriptRoot/scripts/Sign-Update.ps1" -File (Join-Path $Output 'LocalFurtherCtrl.exe') }
    $packages = (Get-Content -LiteralPath obj/project.assets.json -Raw | ConvertFrom-Json).packageFolders.PSObject.Properties.Name
    foreach ($folder in $packages) {
        $notices = Join-Path $folder 'skiasharp.nativeassets.win32/3.119.0/THIRD-PARTY-NOTICES.txt'
        if (Test-Path -LiteralPath $notices) {
            Copy-Item -LiteralPath $notices -Destination "$Output/SkiaSharp-NOTICES.txt"
            break
        }
    }
    if (!(Test-Path -LiteralPath "$Output/SkiaSharp-NOTICES.txt")) { throw 'Missing notices.' }
    $wv = ([xml](Get-Content LocalFurtherCtrl.csproj -Raw)).Project.ItemGroup.PackageReference |
        Where-Object Include -eq 'Microsoft.Web.WebView2'
    $sdk = $packages | ForEach-Object { Join-Path $_ "microsoft.web.webview2/$($wv.Version)" } |
        Where-Object { Test-Path -LiteralPath $_ } | Select-Object -First 1
    if (!$sdk) { throw 'Missing WebView2 SDK notices.' }
    Get-Content -LiteralPath "$sdk/LICENSE.txt","$sdk/NOTICE.txt" | Set-Content "$Output/WebView2-NOTICES.txt" -Encoding utf8
    Copy-Item -LiteralPath 'README.md','LICENSE' -Destination $Output
    $files = 'LocalFurtherCtrl.exe','README.md','LICENSE','THIRD-PARTY.txt','SkiaSharp-NOTICES.txt','WebView2-NOTICES.txt' | ForEach-Object { Join-Path $Output $_ }
    Compress-Archive -LiteralPath $files -DestinationPath "$Output/LocalFurtherCtrl-win-x64.zip" -CompressionLevel NoCompression -Force
    Get-ChildItem -LiteralPath $Output
} finally {
    Pop-Location
}
