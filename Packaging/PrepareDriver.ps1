# Pin the official WinDivert 2.2.2-A distribution and the two Windows x64 components.
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot
$cache = Join-Path $root 'artifacts'
$dest = Join-Path $cache 'driver'
New-Item -ItemType Directory -Force -Path $dest | Out-Null
$zip = Join-Path $cache 'WinDivert-2.2.2-A.zip'
if (!(Test-Path $zip)) {
    Invoke-WebRequest 'https://github.com/basil00/WinDivert/releases/download/v2.2.2/WinDivert-2.2.2-A.zip' -OutFile $zip
}
if ((Get-FileHash $zip).Hash -ne '63CB41763BB4B20F600B6DE04E991A9C2BE73279E317D4D82F237B150C5F3F15') { throw 'Unexpected archive digest' }
$archive = [IO.Compression.ZipFile]::OpenRead($zip)
try {
    foreach ($name in 'x64/WinDivert64.sys','x64/WinDivert.dll','LICENSE') {
        $file = Join-Path $dest (Split-Path $name -Leaf)
        [IO.Compression.ZipFileExtensions]::ExtractToFile($archive.GetEntry("WinDivert-2.2.2-A/$name"),$file,$true)
    }
} finally { $archive.Dispose() }
if ((Get-FileHash "$dest\WinDivert64.sys").Hash -ne '8DA085332782708D8767BCACE5327A6EC7283C17CFB85E40B03CD2323A90DDC2' -or
    (Get-FileHash "$dest\WinDivert.dll").Hash -ne 'C1E060EE19444A259B2162F8AF0F3FE8C4428A1C6F694DCE20DE194AC8D7D9A2') { throw 'Unexpected WinDivert component digest' }
