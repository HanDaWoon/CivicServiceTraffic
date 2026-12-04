param(
    [string]$GamePath = "${env:ProgramFiles(x86)}\Steam\steamapps\common\Cities Skylines II",
    [Parameter(Mandatory)]
    [string]$HarmonyPackageDirectory
)
$ErrorActionPreference = 'Stop'
$managed = Join-Path $GamePath 'Cities2_Data/Managed'
$outDir = Join-Path $PSScriptRoot 'dist/CivicServiceTraffic'
$harmonyRoot = (Resolve-Path -LiteralPath $HarmonyPackageDirectory).Path
$harmony = Join-Path $harmonyRoot 'lib/net48/0Harmony.dll'
$license = Join-Path $harmonyRoot 'LICENSE'
if (!(Test-Path -LiteralPath $license -PathType Leaf) -or !(Test-Path -LiteralPath $harmony -PathType Leaf)) {
    throw 'Extract the official Lib.Harmony 2.2.2 NuGet package and supply its root in -HarmonyPackageDirectory.'
}
$expectedHarmonyHash = '0DE0118C8F1D4408DE389CA33B46D2FF7778F3A8541B430CAE729EC913D899C7'
if ((Get-FileHash -LiteralPath $harmony -Algorithm SHA256).Hash -ne $expectedHarmonyHash) {
    throw 'Expected the .NET Framework 4.8 DLL from the official Lib.Harmony 2.2.2 package.'
}
$assemblies = 'mscorlib','System','System.Core','netstandard','Game','Unity.Entities','Unity.Collections',
    'Unity.Mathematics','UnityEngine.CoreModule','Colossal.Core','Colossal.Collections','Colossal.Mathematics',
    'Colossal.Logging','Colossal.UI.Binding','Unity.Burst'
Add-Type -Path "$PSHOME/Microsoft.CodeAnalysis.dll"
Add-Type -Path "$PSHOME/Microsoft.CodeAnalysis.CSharp.dll"
$refs = [Microsoft.CodeAnalysis.MetadataReference[]] @(
    foreach ($name in $assemblies) {
        [Microsoft.CodeAnalysis.MetadataReference]::CreateFromFile((Join-Path $managed "$name.dll"))
    }
    [Microsoft.CodeAnalysis.MetadataReference]::CreateFromFile($harmony)
)
$sources = [Microsoft.CodeAnalysis.SyntaxTree[]] @(foreach ($file in (Get-ChildItem -LiteralPath $PSScriptRoot -Filter '*.cs' -File | Sort-Object Name)) {
    [Microsoft.CodeAnalysis.CSharp.CSharpSyntaxTree]::ParseText([IO.File]::ReadAllText($file.FullName))
})
$options = [Microsoft.CodeAnalysis.CSharp.CSharpCompilationOptions]::new([Microsoft.CodeAnalysis.OutputKind]::DynamicallyLinkedLibrary)
$build = [Microsoft.CodeAnalysis.CSharp.CSharpCompilation]::Create('CivicServiceTraffic', $sources, $refs,
    $options.WithDeterministic($true).WithOptimizationLevel([Microsoft.CodeAnalysis.OptimizationLevel]::Release))
$stream = [IO.MemoryStream]::new()
try {
    $result = $build.Emit($stream)
    if (!$result.Success) { throw ($result.Diagnostics -join [Environment]::NewLine) }
    New-Item -ItemType Directory -Path $outDir -Force | Out-Null
    [IO.File]::WriteAllBytes((Join-Path $outDir 'CivicServiceTraffic.dll'), $stream.ToArray())
    Copy-Item -LiteralPath $harmony -Destination $outDir -Force
    Copy-Item -LiteralPath $license -Destination (Join-Path $outDir '0Harmony-LICENSE.txt') -Force
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'THIRD-PARTY-NOTICES.txt') -Destination $outDir -Force
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'CivicServiceTraffic.mjs'),(Join-Path $PSScriptRoot 'CivicServiceTraffic.css') -Destination $outDir -Force
    Write-Output (Join-Path $outDir 'CivicServiceTraffic.dll')
} finally { $stream.Dispose() }
