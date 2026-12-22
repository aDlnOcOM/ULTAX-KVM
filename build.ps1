param([switch]$Test, [switch]$Preview, [switch]$ClipboardTest, [switch]$VideoTest)
$ErrorActionPreference = 'Stop'
Set-Location -LiteralPath $PSScriptRoot
$env:DOTNET_CLI_HOME = Join-Path $PSScriptRoot '.dotnet'
$env:DOTNET_NOLOGO = '1'
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
$env:DOTNET_SKIP_FIRST_TIME_EXPERIENCE = '1'
$env:DOTNET_ADD_GLOBAL_TOOLS_TO_PATH = '0'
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
& $compiler /nologo /std:c++20 /permissive- /utf-8 /W4 /WX /EHsc /O2 /MT /LD /guard:cf /Foout\ .\src\native\input.cpp .\src\native\clipboard.cpp user32.lib /link /DYNAMICBASE /NXCOMPAT /IMPLIB:out\UltaxInput.lib "/OUT:$output\UltaxInput.dll"
if ($LASTEXITCODE) { throw 'Native build failed.' }
& $compiler /nologo /std:c++20 /permissive- /utf-8 /W4 /WX /EHsc /O2 /MT /LD /guard:cf /Foout\audio.obj .\src\native\audio.cpp ole32.lib uuid.lib wtsapi32.lib /link /DYNAMICBASE /NXCOMPAT /IMPLIB:out\UltaxAudio.lib "/OUT:$output\UltaxAudio.dll"
if ($LASTEXITCODE) { throw 'Audio build failed.' }
& $compiler /nologo /std:c++20 /permissive- /utf-8 /W4 /WX /external:anglebrackets /external:W0 /EHsc /O2 /MT /LD /guard:cf /Foout\video.obj .\src\native\video.cpp windowsapp.lib d3d11.lib dxgi.lib user32.lib ole32.lib cfgmgr32.lib /link /DYNAMICBASE /NXCOMPAT /IMPLIB:out\UltaxVideo.lib "/OUT:$output\UltaxVideo.dll"
if ($LASTEXITCODE) { throw 'Video build failed.' }
& $compiler /nologo /std:c++20 /permissive- /utf-8 /W4 /WX /external:anglebrackets /external:W0 /EHsc /O2 /MT /LD /guard:cf /Foout\h264.obj .\src\native\h264.cpp ole32.lib oleaut32.lib mfplat.lib mfuuid.lib wmcodecdspuuid.lib strmiids.lib /link /DYNAMICBASE /NXCOMPAT /IMPLIB:out\UltaxCodec.lib "/OUT:$output\UltaxCodec.dll"
if ($LASTEXITCODE) { throw 'Codec build failed.' }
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
    & $compiler /nologo /std:c++20 /permissive- /utf-8 /W4 /WX /EHsc /MT /Foout\ .\tests\clipboard_test.cpp .\out\clipboard.obj user32.lib /Feout\clipboard_test.exe
    if ($LASTEXITCODE) { throw 'Clipboard test build failed.' }
    & .\out\clipboard_test.exe
    if ($LASTEXITCODE -notin 0,77) { throw "Clipboard test failed ($LASTEXITCODE)." }
}
dotnet publish .\src\Kvm\Kvm.csproj -c Release --no-self-contained -o $output --source .\out\offline -p:UseSharedCompilation=false
if ($LASTEXITCODE) { throw 'WPF build failed.' }
if ($Test) {
    dotnet "$output\ULTAXKVM.dll" --self-test
    if ($LASTEXITCODE) { throw 'Tests failed.' }
}
if ($Preview) {
    dotnet "$output\ULTAXKVM.dll" --preview
    if ($LASTEXITCODE) { throw 'Rendering failed.' }
}
Copy-Item -LiteralPath '.\README.md', '.\LICENSE' -Destination $output -Force
New-Item -ItemType Directory -Path "$output\docs" -Force | Out-Null
Copy-Item -LiteralPath '.\docs\virtual-display.md' -Destination "$output\docs" -Force
$expected = @(
    'ULTAXKVM.exe', 'ULTAXKVM.dll', 'ULTAXKVM.deps.json', 'ULTAXKVM.runtimeconfig.json',
    'UltaxInput.dll', 'UltaxAudio.dll', 'UltaxVideo.dll', 'UltaxCodec.dll',
    'README.md', 'LICENSE', 'Fonts\LICENSE.txt', 'docs\virtual-display.md'
)
$files = Get-ChildItem -LiteralPath $output -File -Force -Recurse |
    ForEach-Object { $_.FullName.Substring($output.Length + 1) }
$mismatch = Compare-Object $expected $files
if ($mismatch) { throw "Unexpected or missing release files: $($mismatch.InputObject -join ', ')" }
$version = ([xml](Get-Content -LiteralPath '.\src\Kvm\Kvm.csproj' -Raw)).Project.PropertyGroup.Version
$product = (Get-Item -LiteralPath "$output\ULTAXKVM.exe").VersionInfo.ProductVersion
if ($version -notmatch '^\d+\.\d+\.\d+$' -or $product.Split('+')[0] -ne $version) {
    throw "Unexpected release version: $product"
}
$name = "ULTAXKVM-$version-win-x64.zip"
$zip = Join-Path $PSScriptRoot "dist\$name"
Compress-Archive -LiteralPath $output -DestinationPath $zip -Force
$sha256 = (Get-FileHash -LiteralPath $zip -Algorithm SHA256).Hash.ToLowerInvariant()
[IO.File]::WriteAllText("$zip.sha256", "$sha256  $name" + [char]10, [Text.Encoding]::ASCII)
Write-Output "$sha256  $name"
