# Run in PowerShell 7 on Windows.
$ErrorActionPreference = 'Stop'
Push-Location (Split-Path $PSScriptRoot)
try {
    & "$PSScriptRoot/PrepareDriver.ps1"
    $version = ([xml](Get-Content NetMonitor.csproj -Raw)).Project.PropertyGroup.Version
    dotnet publish NetMonitor.csproj -c Release -r win-x64 --self-contained true -o dist/NetMonitor -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true
    if ($LASTEXITCODE) { throw 'Publish failed' }
    $check = Start-Process .\dist\NetMonitor\NetMonitor.exe -ArgumentList '--check' -WindowStyle Hidden -Wait -PassThru
    if ($check.ExitCode) { throw "Self-check failed: $($check.ExitCode)" }

    $assets = Get-Content obj/project.assets.json -Raw | ConvertFrom-Json -AsHashtable
    $root = @($assets.packageFolders.Keys)[0]
    $packages = @($assets.libraries.Values.path)
    $packages += @($assets.project.frameworks.Values.downloadDependencies | Where-Object name -Match 'app.runtime.win-x64$' | ForEach-Object {
        "$($_.name)/$($_.version.TrimStart('[').Split(',')[0])"
    })
    $notices = foreach ($id in ($packages | Sort-Object -Unique)) {
        $dir = Join-Path $root $id
        $metadata = ([xml](Get-Content "$dir\*.nuspec" -Raw)).package.metadata
        "$id  $($metadata.license.InnerText)  $($metadata.copyright)  $($metadata.projectUrl)"
    }
    $seen = @{}
    foreach ($id in $packages) {
        foreach ($file in (Get-ChildItem (Join-Path $root $id) -File -Filter '*.txt' | Where-Object Name -Match 'license|notice')) {
            $hash = (Get-FileHash $file.FullName).Hash
            if (!$seen[$hash]) {
                $seen[$hash] = $true
                $notices += Get-Content $file.FullName -Raw
            }
        }
    }
    $notices += 'WinDivert 2.2.2-A, Copyright Basil, LGPLv3. Unmodified dynamically loaded x64 components. Source and build instructions: https://github.com/basil00/WinDivert/tree/v2.2.2'
    $notices += Get-Content artifacts/driver/LICENSE -Raw
    Set-Content dist/NetMonitor/ThirdPartyNotices.txt -Value $notices -Encoding utf8
    if (!(Test-Path artifacts/tools/wix.exe)) {
        dotnet tool install wix --version 5.0.2 --tool-path artifacts/tools
        if ($LASTEXITCODE) { throw 'WiX install failed' }
    }
    $env:DOTNET_ROLL_FORWARD = 'Major'
    $installer = "dist/NetMonitor-$version-x64.msi"
    & .\artifacts\tools\wix.exe build Packaging/NetMonitor.wxs -arch x64 -d "Version=$version" -o $installer
    if ($LASTEXITCODE) { throw 'MSI build failed' }
    $portable = "dist/NetMonitor-$version-portable.zip"
    Compress-Archive -Path dist/NetMonitor/NetMonitor.exe,dist/NetMonitor/ThirdPartyNotices.txt -DestinationPath $portable -Force
    Get-FileHash $installer,$portable | ForEach-Object { "$($_.Hash)  $(Split-Path $_.Path -Leaf)" } | Set-Content dist/SHA256SUMS.txt -Encoding ascii
} finally { Pop-Location }
