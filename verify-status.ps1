param([string]$GamePath = "${env:ProgramFiles(x86)}\Steam\steamapps\common\Cities Skylines II")
$ErrorActionPreference = 'Stop'
$managed = Join-Path $GamePath 'Cities2_Data/Managed'
foreach ($name in 'Unity.Collections','Unity.Entities','Unity.Mathematics','UnityEngine.CoreModule','Colossal.Core','Game') {
    $null = [Reflection.Assembly]::LoadFrom((Join-Path $managed "$name.dll"))
}
$dll = [Reflection.Assembly]::LoadFrom((Join-Path $PSScriptRoot 'dist/CivicServiceTraffic/CivicServiceTraffic.dll'))
$method = $dll.GetType('CivicServiceTraffic.PickupSystem').GetMethod('HearseStatus', [Reflection.BindingFlags]'NonPublic,Static')
function Entity([int]$index) {
    $e = [Unity.Entities.Entity]::new()
    $e.Index = $index
    $e.Version = 1
    return $e
}
$person, $request, $car, $facility, $other = 1..5 | ForEach-Object { Entity $_ }
$none = [Unity.Entities.Entity]::Null
function Check($expected, $seat, $handler, $target, $activeRequest, $case) {
    $live = [Game.Vehicles.Hearse]::new($none,0)
    $live.m_State = [Game.Vehicles.HearseFlags]::AtTarget
    $live.m_TargetCorpse = $target
    $live.m_TargetRequest = $activeRequest
    $actual = $method.Invoke($null, @($person,$request,$car,$seat,$handler,$facility,$live))
    if ($actual -ne $expected) {throw "$case expected '$expected', got '$actual'"}
}
Check $null $none $none $person $request 'Withdrawn dispatch with stale vehicle targets'
Check $null $none $other $person $request 'Reassigned to another handler'
Check $null $none $facility $other $other 'Same facility vehicle retargeted to another request'
Check 'arrived' $none $facility $person $request 'Facility assignment with matching patient'
Check 'vehicle' $none $car $other $other 'Direct assignment at another site'
Check 'arrived' $none $car $person $request 'Arrival at the requested patient'
Check 'onboard' $car $none $other $none 'Verified seat after request deletion'
Write-Output 'Passed seven live hearse status and reassignment checks.'
$ui = $dll.GetType('CivicServiceTraffic.RequestStatusUISystem')
$retains = $ui.GetMethod('RetainsReservation',[Reflection.BindingFlags]'NonPublic,Static').CreateDelegate([Func[Unity.Entities.Entity,Unity.Entities.Entity,byte,byte,bool]])
if (!$retains.Invoke($person,$person,2,3) -or !$retains.Invoke($person,$other,4,4) -or
    !$retains.Invoke($person,$other,0,0) -or $retains.Invoke($person,$other,4,5)) {
    throw 'Native producer target and dispatch-index reservation rules did not match'
}
Write-Output 'Passed native direct and shared reservation checks.'
$null = [Reflection.Assembly]::LoadFrom((Join-Path $managed 'Colossal.Mono.Cecil.dll'))
$module = [Colossal.Mono.Cecil.ModuleDefinition]::ReadModule($dll.Location)
try {
    $statusUI = $module.GetType($ui.FullName)
    $serialize = ($statusUI.Methods | Where-Object Name -eq 'WriteStatus').Body.Instructions
    $timestamp = ($statusUI.Methods | Where-Object Name -eq 'WriteTime').Body.Instructions
    if (!($serialize | Where-Object { $_.Operand -like '*Dictionary*::Clear()' }) -or
        !($timestamp | Where-Object { $_.Operand -like '*Dictionary*::TryGetValue(*' }) -or
        !($timestamp | Where-Object { $_.Operand -like '*Dictionary*::Add(*' })) {
        throw 'Clock label reuse must be scoped to a single panel refresh.'
    }
} finally { $module.Dispose() }
& node (Join-Path $PSScriptRoot 'verify-status.mjs')
if ($LASTEXITCODE -ne 0) {throw "Request panel checks failed with exit code $LASTEXITCODE"}
