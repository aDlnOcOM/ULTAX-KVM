param([switch]$Test, [switch]$Preview, [switch]$ClipboardTest)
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
$env:INCLUDE = "$($vc.FullName)\include;$inc\shared;$inc\ucrt;$inc\um;$inc\winrt"
$env:LIB = "$($vc.FullName)\lib\x64;$libs\ucrt\x64;$libs\um\x64"
$compiler = Join-Path $vc.FullName 'bin\Hostx64\x64\cl.exe'
& $compiler /nologo /std:c++20 /permissive- /utf-8 /W4 /WX /EHsc /O2 /MT /LD /guard:cf /Foout\ .\src\native\input.cpp .\src\native\clipboard.cpp user32.lib /link /DYNAMICBASE /NXCOMPAT /IMPLIB:out\UltaxInput.lib "/OUT:$output\UltaxInput.dll"
if ($LASTEXITCODE) { throw 'Native build failed.' }
& $compiler /nologo /std:c++20 /permissive- /utf-8 /W4 /WX /EHsc /O2 /MT /LD /guard:cf /Foout\audio.obj .\src\native\audio.cpp ole32.lib uuid.lib wtsapi32.lib /link /DYNAMICBASE /NXCOMPAT /IMPLIB:out\UltaxAudio.lib "/OUT:$output\UltaxAudio.dll"
if ($LASTEXITCODE) { throw 'Audio build failed.' }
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
Compress-Archive -Path $output -DestinationPath '.\dist\ULTAXKVM-0.0.4-win-x64.zip' -Force
