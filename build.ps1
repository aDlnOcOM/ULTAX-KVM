param([switch]$Test, [switch]$Preview, [switch]$ClipboardTest, [switch]$VideoTest, [switch]$CodecProbe, [switch]$Restore)
$ErrorActionPreference = 'Stop'
Set-Location -LiteralPath $PSScriptRoot
$env:DOTNET_CLI_HOME = Join-Path $PSScriptRoot '.dotnet'
$env:DOTNET_NOLOGO = '1'
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
$env:DOTNET_SKIP_FIRST_TIME_EXPERIENCE = '1'
$env:DOTNET_ADD_GLOBAL_TOOLS_TO_PATH = '0'
$env:NUGET_PACKAGES = Join-Path $PSScriptRoot '.dotnet\packages'
$dotnet = Join-Path $PSScriptRoot 'out\sdk-10.0.405\dotnet.exe'
if (!(Test-Path -LiteralPath $dotnet)) { $dotnet = (Get-Command dotnet.exe).Source }
if ((& $dotnet --version) -notmatch '^10\.') { throw 'Use .NET SDK 10 x64.' }
$source = if ($Restore) { 'https://api.nuget.org/v3/index.json' } else { '.\out\offline' }
$manifest = Join-Path $PSScriptRoot 'out\publish-list.txt'
$output = Join-Path $PSScriptRoot 'dist\ULTAXKVM'
New-Item -ItemType Directory -Path $output, '.\out', '.\out\offline' -Force | Out-Null
$tools = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio\Installer\vswhere.exe'
$vs = & $tools -latest -products '*' -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath
$vc = Get-ChildItem -Directory -LiteralPath (Join-Path $vs 'VC\Tools\MSVC') | Sort-Object Name -Descending | Select-Object -First 1
$sdk = (Get-ItemProperty -LiteralPath 'HKLM:\SOFTWARE\Microsoft\Windows Kits\Installed Roots').KitsRoot10
$kit = Get-ChildItem -LiteralPath "$sdk\Include" -Directory | Where-Object { Test-Path "$($_.FullName)\um\windows.h" } | Sort-Object Name -Descending | Select-Object -First 1
$inc = $kit.FullName
$libs = Join-Path "$sdk\Lib" $kit.Name
$env:INCLUDE = "$($vc.FullName)\include;$inc\shared;$inc\ucrt;$inc\um;$inc\winrt;$inc\cppwinrt"
$env:LIB = "$($vc.FullName)\lib\x64;$libs\ucrt\x64;$libs\um\x64"
$compiler = Join-Path $vc.FullName 'bin\Hostx64\x64\cl.exe'
& $compiler /nologo /std:c++20 /permissive- /utf-8 /W4 /WX /EHsc /O2 /MT /guard:cf /Foout\update.obj .\src\native\update.cpp "/Fe$output\UltaxUpdate.exe" /link /DYNAMICBASE /NXCOMPAT
if ($LASTEXITCODE) { throw 'Update worker build failed.' }
& $compiler /nologo /std:c++20 /permissive- /utf-8 /W4 /WX /EHsc /O2 /MT /LD /guard:cf /Foout\ .\src\native\input.cpp .\src\native\clipboard.cpp user32.lib gdi32.lib shell32.lib /link /DYNAMICBASE /NXCOMPAT /IMPLIB:out\UltaxInput.lib "/OUT:$output\UltaxInput.dll"
if ($LASTEXITCODE) { throw 'Native build failed.' }
& $compiler /nologo /std:c++20 /permissive- /utf-8 /W4 /WX /EHsc /O2 /MT /LD /guard:cf /Foout\audio.obj .\src\native\audio.cpp ole32.lib uuid.lib wtsapi32.lib /link /DYNAMICBASE /NXCOMPAT /IMPLIB:out\UltaxAudio.lib "/OUT:$output\UltaxAudio.dll"
if ($LASTEXITCODE) { throw 'Audio build failed.' }
& $compiler /nologo /std:c++20 /permissive- /utf-8 /W4 /WX /external:anglebrackets /external:W0 /EHsc /O2 /MT /LD /guard:cf /Foout\video.obj .\src\native\video.cpp windowsapp.lib d3d11.lib dxgi.lib user32.lib ole32.lib cfgmgr32.lib /link /DYNAMICBASE /NXCOMPAT /IMPLIB:out\UltaxVideo.lib "/OUT:$output\UltaxVideo.dll"
if ($LASTEXITCODE) { throw 'Video build failed.' }
& $compiler /nologo /std:c++20 /permissive- /utf-8 /W4 /WX /external:anglebrackets /external:W0 /EHsc /O2 /MT /LD /guard:cf /Foout\h264.obj .\src\native\h264.cpp ole32.lib oleaut32.lib mfplat.lib mfuuid.lib wmcodecdspuuid.lib strmiids.lib /link /DYNAMICBASE /NXCOMPAT /IMPLIB:out\UltaxCodec.lib "/OUT:$output\UltaxCodec.dll"
if ($LASTEXITCODE) { throw 'Codec build failed.' }
if ($CodecProbe) {
    & $compiler /nologo /std:c++20 /permissive- /utf-8 /W4 /WX /external:anglebrackets /external:W0 /EHsc /O2 /MT /Foout\codec_probe.obj .\tests\codec_probe.cpp ole32.lib oleaut32.lib mfplat.lib mfuuid.lib wmcodecdspuuid.lib strmiids.lib /Feout\codec_probe.exe
    if ($LASTEXITCODE) { throw '4K codec probe build failed.' }
    & .\out\codec_probe.exe
    if ($LASTEXITCODE -eq 77) { Write-Warning 'No local H.264 codec passed the 4K probe.' }
    elseif ($LASTEXITCODE) { throw "4K codec probe failed ($LASTEXITCODE)." }
}
if ($Test -or $VideoTest) {
    & $compiler /nologo /std:c++20 /permissive- /utf-8 /W4 /WX /EHsc /O2 /MT /Foout\color_test.obj .\tests\color_test.cpp /Feout\color_test.exe
    if ($LASTEXITCODE) { throw 'Color test build failed.' }
    & .\out\color_test.exe
    if ($LASTEXITCODE) { throw 'Color conversion mismatch.' }
}
if ($VideoTest) {
    & $compiler /nologo /std:c++20 /permissive- /utf-8 /W4 /WX /external:anglebrackets /external:W0 /EHsc /O2 /MT /Foout\capture_test.obj .\tests\capture_test.cpp windowsapp.lib d3d11.lib dxgi.lib user32.lib ole32.lib gdi32.lib /Feout\capture_test.exe
    if ($LASTEXITCODE) { throw 'Capture test build failed.' }
    & .\out\capture_test.exe
    if ($LASTEXITCODE) { throw 'Capture test failed.' }
}
if ($Test -or $ClipboardTest) {
    & $compiler /nologo /std:c++20 /permissive- /utf-8 /W4 /WX /EHsc /MT /Foout\ .\tests\clipboard_test.cpp .\out\clipboard.obj user32.lib gdi32.lib shell32.lib /Feout\clipboard_test.exe
    if ($LASTEXITCODE) { throw 'Clipboard test build failed.' }
    & .\out\clipboard_test.exe
    if ($LASTEXITCODE -notin 0,77) { throw "Clipboard test failed ($LASTEXITCODE)." }
}
& $dotnet publish .\src\Kvm\Kvm.csproj -c Release -r win-x64 --self-contained true -o $output --source $source -p:UseSharedCompilation=false "-p:ReleaseManifest=$manifest"
if ($LASTEXITCODE) { throw 'WPF build failed. For the first build use .\build.ps1 -Restore.' }
if ($Test) {
    & "$output\ULTAXKVM.exe" --self-test | Write-Output
    if ($LASTEXITCODE) { throw 'Tests failed.' }
}
if ($Preview) {
    & "$output\ULTAXKVM.exe" --preview | Write-Output
    if ($LASTEXITCODE) { throw 'Rendering failed.' }
}
Copy-Item -LiteralPath '.\README.md', '.\LICENSE' -Destination $output -Force
New-Item -ItemType Directory -Path "$output\docs" -Force | Out-Null
Copy-Item -LiteralPath '.\docs\virtual-display.md' -Destination "$output\docs" -Force
$version = ([xml](Get-Content -LiteralPath '.\src\Kvm\Kvm.csproj' -Raw)).Project.PropertyGroup.Version
if ($version -notmatch '^\d+\.\d+\.\d+(-dev\.\d+)?$') { throw "Unexpected release version: $version" }
$guide = if ($version -like '*-dev.*') { "docs\$version.md" } else { "docs\releases\$version.md" }
Copy-Item -LiteralPath $guide -Destination "$output\docs\release-notes.md" -Force
$runtime = (Get-Content -LiteralPath "$output\ULTAXKVM.runtimeconfig.json" -Raw | ConvertFrom-Json).runtimeOptions
$core = ($runtime.includedFrameworks | Where-Object name -eq 'Microsoft.NETCore.App').version
$desktop = ($runtime.includedFrameworks | Where-Object name -eq 'Microsoft.WindowsDesktop.App').version
if ($core -notmatch '^10\.0\.\d+$' -or $desktop -ne $core) { throw 'Expected matching .NET 10 runtimes.' }
$legal = Join-Path $output 'docs\dotnet'
New-Item -ItemType Directory -Path $legal -Force | Out-Null
$pack = Join-Path $env:NUGET_PACKAGES "microsoft.netcore.app.runtime.win-x64\$core"
Copy-Item -LiteralPath "$pack\LICENSE.TXT", "$pack\THIRD-PARTY-NOTICES.TXT" -Destination $legal -Force
Copy-Item -LiteralPath "$env:NUGET_PACKAGES\microsoft.windowsdesktop.app.runtime.win-x64\$desktop\LICENSE" -Destination "$legal\WindowsDesktop-LICENSE.txt" -Force
Write-Output "Bundled .NET Desktop Runtime $desktop (win-x64)"
$published = Get-Content -LiteralPath $manifest -Encoding UTF8
foreach ($file in 'ULTAXKVM.exe', 'ULTAXKVM.dll', 'hostfxr.dll', 'hostpolicy.dll', 'coreclr.dll', 'PresentationFramework.dll') {
    if ($file -notin $published) { throw "Missing standalone component: $file" }
}
$expected = $published + @(
    'UltaxUpdate.exe', 'docs\package-files.txt',
    'UltaxInput.dll', 'UltaxAudio.dll', 'UltaxVideo.dll', 'UltaxCodec.dll',
    'README.md', 'LICENSE', 'docs\virtual-display.md', 'docs\release-notes.md',
    'docs\dotnet\LICENSE.TXT', 'docs\dotnet\THIRD-PARTY-NOTICES.TXT', 'docs\dotnet\WindowsDesktop-LICENSE.txt'
)
[IO.File]::WriteAllLines("$output\docs\package-files.txt", [string[]]($expected | ForEach-Object { $_.Replace('\', '/') } | Sort-Object), [Text.Encoding]::UTF8)
$files = Get-ChildItem -LiteralPath $output -File -Force -Recurse |
    ForEach-Object { $_.FullName.Substring($output.Length + 1) }
$mismatch = Compare-Object $expected $files
if ($mismatch) { throw "Unexpected or missing release files: $($mismatch.InputObject -join ', ')" }
$product = (Get-Item -LiteralPath "$output\ULTAXKVM.exe").VersionInfo.ProductVersion
if ($product.Split('+')[0] -ne $version) {
    throw "Unexpected release version: $product"
}
$name = "ULTAXKVM-$version-win-x64.zip"
$zip = Join-Path $PSScriptRoot "dist\$name"
Compress-Archive -LiteralPath $output -DestinationPath $zip -Force
$sha256 = (Get-FileHash -LiteralPath $zip -Algorithm SHA256).Hash.ToLowerInvariant()
[IO.File]::WriteAllText("$zip.sha256", "$sha256  $name" + [char]10, [Text.Encoding]::ASCII)
Write-Output "$sha256  $name"
