# This signature protects the built-in updater. It is not Windows Authenticode.
param([Parameter(Mandatory)][string] $File)
$ErrorActionPreference = 'Stop'
$path = (Resolve-Path -LiteralPath $File).ProviderPath
$version = (Get-Item -LiteralPath $path).VersionInfo.ProductVersion.Split('+')[0]
$dir = Join-Path $env:USERPROFILE '.android\LocalFurtherCtrl'
$protected = (Get-Content -LiteralPath (Join-Path $dir 'release.dpapi') -Raw).Trim()
$cert = [System.Security.Cryptography.X509Certificates.X509Certificate2]::new(
    (Join-Path $dir 'release.p12'), (ConvertTo-SecureString $protected),
    [System.Security.Cryptography.X509Certificates.X509KeyStorageFlags]::EphemeralKeySet)
$key = [System.Security.Cryptography.X509Certificates.RSACertificateExtensions]::GetRSAPrivateKey($cert)
try {
    $id = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($key.ExportSubjectPublicKeyInfo()))
    if ($id -ne '9D21D32742C367B4CBB05AE248F2CB0BDE9E9CAA47AD218A68F166BAA1114AAD') { throw 'Unexpected publisher key.' }
    $magic = [Text.Encoding]::ASCII.GetBytes('LFCWUP01')
    $data = [IO.File]::ReadAllBytes($path)
    $length = $data.Length
    if ([Text.Encoding]::ASCII.GetString($data, $length-8, 8) -eq 'LFCWUP01') { $length -= 392 }
    $sha = [Security.Cryptography.SHA256]::Create()
    try { $digest = [Convert]::ToHexString($sha.ComputeHash($data,0,$length)) } finally { $sha.Dispose() }
    $message = [Text.Encoding]::ASCII.GetBytes("LocalFurtherCtrl/windows/stable/$version/$digest")
    $signature = $key.SignData($message,[Security.Cryptography.HashAlgorithmName]::SHA256,
        [Security.Cryptography.RSASignaturePadding]::Pkcs1)
    $output = [IO.File]::Open($path,'Open','Write','None')
    try {
        $output.Position = $length
        $output.Write($signature)
        $output.Write($magic)
        $output.Flush($true)
    } finally { $output.Dispose() }
    Write-Output "Signed Windows update $version"
} finally {
    $key.Dispose()
    $cert.Dispose()
}
