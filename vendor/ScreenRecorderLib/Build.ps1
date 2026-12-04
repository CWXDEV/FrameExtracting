param(
    [string]$PlatformToolset = 'v145',
    [string]$WindowsSdk = '10.0.26100.0'
)

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
$vswhere = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio/Installer/vswhere.exe'
$msbuild = & $vswhere -latest -products '*' -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -find 'MSBuild/Current/Bin/MSBuild.exe' |
    Select-Object -First 1
if (!$msbuild) {
    throw 'Visual Studio Build Tools with MSVC is required.'
}

$revision = '646383234187efd3854e6b1069612b80c3ab9981'
$source = (New-Item -ItemType Directory -Force (Join-Path $PSScriptRoot "obj/$([Guid]::NewGuid())")).FullName
git -C $source init --quiet
git -C $source fetch --quiet --depth=1 'https://github.com/sskodje/ScreenRecorderLib.git' $revision
git -C $source -c core.autocrlf=false checkout --quiet --detach FETCH_HEAD
git -C $source apply --whitespace=nowarn (Join-Path $PSScriptRoot 'recording.patch')

@'
<Project>
  <ItemDefinitionGroup>
    <ClCompile><UseFullPaths>false</UseFullPaths></ClCompile>
  </ItemDefinitionGroup>
</Project>
'@ | Set-Content (Join-Path $source 'Directory.Build.props')

$oldCompilerOptions = $env:_CL_
$oldLinkerOptions = $env:_LINK_
try {
    $env:_CL_ = "$oldCompilerOptions /D_SILENCE_EXPERIMENTAL_COROUTINE_DEPRECATION_WARNINGS"
    $env:_LINK_ = "$oldLinkerOptions /PDBALTPATH:%_PDB%"
    $buildArgs = @('/m', '/nologo', '/v:minimal', '/p:Configuration=Release', '/p:Platform=x64',
        "/p:PlatformToolset=$PlatformToolset", "/p:WindowsTargetPlatformVersion=$WindowsSdk")
    & $msbuild (Join-Path $source 'ScreenRecorderLib/ScreenRecorderLib.vcxproj') @buildArgs
}
finally {
    $env:_CL_ = $oldCompilerOptions
    $env:_LINK_ = $oldLinkerOptions
}

Copy-Item (Join-Path $source 'ScreenRecorderLib/bin/x64/Release/ScreenRecorderLib.dll') (Join-Path $PSScriptRoot 'win-x64')
