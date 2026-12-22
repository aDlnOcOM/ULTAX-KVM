param([switch]$Restore)
$ErrorActionPreference = 'Stop'
Set-Location -LiteralPath $PSScriptRoot
$root = "$PSScriptRoot\out\driver-kits"
$version = '10.0.26100.6584'
$hashes = @{
    'microsoft.windows.wdk.x64' = 'C393D03DFB640B5C92F546B32F6770EF68CD3AAF691956E7D66D8E2C28A1B55E'
    'microsoft.windows.sdk.cpp.x64' = 'C29CE7A4641CB37EE32EBB8078CC65CFBABC7025076BCFBA869039204B1E960D'
    'microsoft.windows.sdk.cpp' = '5D31B38205BDD9AC761B4CB39FBBC6B7209B01C11194324AFC674D7D119483A0'
}
if ($Restore) {
    New-Item -ItemType Directory -Force -Path $root | Out-Null
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    foreach ($id in $hashes.Keys) {
        $file = "$root\$id.$version.nupkg"
        if (!(Test-Path $file)) {
            Invoke-WebRequest -UseBasicParsing "https://api.nuget.org/v3-flatcontainer/$id/$version/$id.$version.nupkg" -OutFile $file
        }
        if ((Get-FileHash -LiteralPath $file).Hash -ne $hashes[$id]) { throw "Invalid SHA256 for $id" }
        if (!(Test-Path "$root\$id")) { [IO.Compression.ZipFile]::ExtractToDirectory($file, "$root\$id") }
    }
}
$tools = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio\Installer\vswhere.exe'
$vs = & $tools -latest -products '*' -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath
$vc = (Get-ChildItem -Directory -LiteralPath "$vs\VC\Tools\MSVC" | Sort-Object Name -Descending | Select-Object -First 1).FullName
$kit = '10.0.26100.0'
$wdk = "$root\microsoft.windows.wdk.x64\c"
$inc = "$root\microsoft.windows.sdk.cpp\c\Include\$kit"
$libs = "$root\microsoft.windows.sdk.cpp.x64\c"
$header = "$wdk\Include\$kit"
if (!(Test-Path "$header\um\iddcx\1.4\IddCx.h")) { throw 'Run build-driver.ps1 -Restore first.' }
$out = "$PSScriptRoot\out\driver-unsigned"
New-Item -ItemType Directory -Path $out -Force | Out-Null
$oldInc = $env:INCLUDE
$oldLib = $env:LIB
try {
    $env:INCLUDE = "$vc\include;$inc\shared;$inc\ucrt;$inc\um;$inc\winrt;$header\shared;$header\um;$header\um\iddcx\1.4;$wdk\Include\wdf\umdf\2.25"
    $env:LIB = "$vc\lib\x64;$libs\ucrt\x64;$libs\um\x64;$wdk\Lib\wdf\umdf\x64\2.25;$wdk\Lib\$kit\um\x64\iddcx\1.4"
    $flags = '/nologo /std:c++20 /permissive- /utf-8 /W4 /WX /external:anglebrackets /external:W0 /EHsc /O2 /MT /guard:cf /D_AMD64_ /DAMD64 /DUNICODE /D_UNICODE /DUMDF_VERSION_MAJOR=2 /DUMDF_VERSION_MINOR=25 /DIDDCX_VERSION_MAJOR=1 /DIDDCX_VERSION_MINOR=4'.Split(' ')
    & "$vc\bin\Hostx64\x64\cl.exe" @flags /Foout\modes_test.obj .\tests\modes_test.cpp /Feout\modes_test.exe
    if ($LASTEXITCODE) { throw 'Mode test build failed.' }
    & .\out\modes_test.exe
    if ($LASTEXITCODE) { throw "Invalid mode list ($LASTEXITCODE)." }
    & "$vc\bin\Hostx64\x64\cl.exe" @flags /LD /Foout\display.obj .\src\driver\display.cpp WdfDriverStubUm.lib IddCxStub.lib OneCoreUAP.lib ntdll.lib dxgi.lib d3d11.lib /link /INCLUDE:FxDriverEntryUm /DYNAMICBASE /NXCOMPAT /IMPLIB:out\UltaxDisplay.lib "/OUT:$out\UltaxDisplay.dll"
    if ($LASTEXITCODE) { throw 'UMDF build failed.' }
} finally {
    $env:INCLUDE = $oldInc
    $env:LIB = $oldLib
}
Copy-Item -LiteralPath .\src\driver\UltaxDisplay.inf -Destination $out -Force
& "$wdk\tools\$kit\x64\InfVerif.exe" /u "$out\UltaxDisplay.inf"
if ($LASTEXITCODE) { throw 'INF validation failed.' }
& "$wdk\bin\$kit\x86\Inf2Cat.exe" "/driver:$out" /os:10_VB_X64,10_CO_X64,10_NI_X64,10_GE_X64
if ($LASTEXITCODE) { throw 'Catalog creation failed.' }
Write-Output "Unsigned test build in $out"
