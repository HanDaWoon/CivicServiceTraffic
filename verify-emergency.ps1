param([string]$GamePath = "${env:ProgramFiles(x86)}\Steam\steamapps\common\Cities Skylines II")

$ErrorActionPreference = 'Stop'
$managed = Join-Path $GamePath 'Cities2_Data/Managed'
$dist = Join-Path $PSScriptRoot 'dist/CivicServiceTraffic'
foreach ($name in 'Unity.Mathematics','Unity.Collections','Unity.Entities','Game') {
    $null = [Reflection.Assembly]::LoadFrom((Join-Path $managed "$name.dll"))
}
$null = [Reflection.Assembly]::LoadFrom((Join-Path $dist '0Harmony.dll'))
$mod = [Reflection.Assembly]::LoadFrom((Join-Path $dist 'CivicServiceTraffic.dll'))
$policy = $mod.GetType('CivicServiceTraffic.EmergencyNavigation', $true)
$static = [Reflection.BindingFlags]'Public,NonPublic,Static'
$emergency = [Game.Vehicles.CarFlags]::Emergency
$warnings = [Game.Vehicles.CarFlags]::Warning

# Check the same eligibility predicate that reads each vehicle's live service state.
function Assert-Dispatch([type]$type, [string[]]$responding, [string[]]$ordinary) {
    $method = $policy.GetMethod('IsResponding', $static, $null, [type[]]@([Game.Vehicles.CarFlags], $type), $null)
    if (!$method) { throw "Missing emergency eligibility check for $($type.Name)." }
    foreach ($label in ($responding + $ordinary)) {
        $state = [Enum]::Parse($type, $label)
        foreach ($flags in $warnings,$emergency,($emergency -bor $warnings)) {
            $expected = ($responding -contains $label) -and (($flags -band $emergency) -ne 0)
            $result = $method.Invoke($null, [object[]]@($flags,$state))
            if ($result -ne $expected) { throw "$($type.Name) $label / $flags expected $expected, got $result." }
        }
    }
}
Assert-Dispatch ([Game.Vehicles.AmbulanceFlags]) @('Dispatched','Transporting,Critical','Returning,Transporting,Critical') @(
    'Returning','Transporting','Returning,Critical','Dispatched,AtTarget','Dispatched,Disabled','Transporting,Critical,Disembarking')
Assert-Dispatch ([Game.Vehicles.PoliceCarFlags]) @('0','AccidentTarget') @(
    'Returning','AccidentTarget,AtTarget','Disembarking','AccidentTarget,Cancelled','Disabled')
Assert-Dispatch ([Game.Vehicles.FireEngineFlags]) @('0','DisasterResponse') @(
    'Returning','Extinguishing','DisasterResponse,Rescueing','Disabled')

# This is the native priority consumed by stop and yield checks in lane navigation.
$car = [Activator]::CreateInstance([Game.Vehicles.Car])
$car.m_Flags = $warnings
if ([Game.Vehicles.VehicleUtils]::GetPriority($car) -ne 100) { throw 'Unexpected ordinary road priority.' }
$car.m_Flags = $emergency
if ([Game.Vehicles.VehicleUtils]::GetPriority($car) -ne 108) { throw 'Unexpected emergency road priority.' }

# Exercise signal decisions independently of Unity's native component store using the
# worker's per-vehicle eligibility cache. Suppress the one-time Unity console message.
$self = [Activator]::CreateInstance([Unity.Entities.Entity])
$self.Index = 1
$self.Version = 1
$laneIterator = [Activator]::CreateInstance([Game.Simulation.CarLaneSpeedIterator])
$laneIterator.m_Entity = $self
$signalForVehicle = $policy.GetMethod('SignalForVehicle', $static)
$policy.GetField('signalLogged', $static).SetValue($null, 1)
$policy.GetField('lastVehicle', $static).SetValue($null, $self)
try {
    foreach ($serviceChunk in $false,$true) {
        $policy.GetField('inServiceChunk', $static).SetValue($null, $serviceChunk)
        foreach ($responding in $false,$true) {
            $policy.GetField('lastResponding', $static).SetValue($null, $responding)
            foreach ($physical in $false,$true) {
                $signal = [Activator]::CreateInstance([Game.Net.LaneSignal])
                if ($physical) { $signal.m_Flags = [Game.Net.LaneSignalFlags]::Physical }
                foreach ($light in [Enum]::GetValues([Game.Net.LaneSignalType])) {
                    $signal.m_Signal = $light
                    $expected = if ($serviceChunk -and $responding -and !$physical -and $light -in 'Stop','SafeStop','Yield') {
                        [Game.Net.LaneSignalType]::Go
                    } else { $light }
                    $actual = $signalForVehicle.Invoke($null, [object[]]@($signal,$laneIterator))
                    if ($actual -ne $expected) { throw "Signal $light (service=$serviceChunk responding=$responding physical=$physical) gave $actual." }
                }
            }
        }
    }
} finally {
    $policy.GetField('inServiceChunk', $static).SetValue($null, $false)
    $policy.GetField('lastVehicle', $static).SetValue($null, [Unity.Entities.Entity]::Null)
    $policy.GetField('lastResponding', $static).SetValue($null, $false)
    $policy.GetField('signalLogged', $static).SetValue($null, 0)
}

# Exercise the shipped transpilers on the installed game's instruction streams. Cecil reads
# IL offline so this check does not need a Unity player or a detour in the host's own runtime.
$null = [Reflection.Assembly]::LoadFrom((Join-Path $managed 'Colossal.Mono.Cecil.dll'))
$gameModule = [Game.Simulation.CarNavigationSystem].Assembly.ManifestModule
$gameIL = [Colossal.Mono.Cecil.ModuleDefinition]::ReadModule($gameModule.FullyQualifiedName)
$modIL = [Colossal.Mono.Cecil.ModuleDefinition]::ReadModule($mod.Location)
$opcodes = @{}
foreach ($field in [Reflection.Emit.OpCodes].GetFields($static)) {
    if ($field.FieldType -eq [Reflection.Emit.OpCode]) { $opcodes[$field.Name] = $field.GetValue($null) }
}
function Invoke-Transpiler($nativeMethod, [string]$patch, [string]$replacement, [int]$expected) {
    $inputIL = [Collections.Generic.List[HarmonyLib.CodeInstruction]]::new()
    foreach ($instruction in $nativeMethod.Body.Instructions) {
        $operand = $instruction.Operand
        if ($operand -is [Colossal.Mono.Cecil.MemberReference]) {
            $operand = $gameModule.ResolveMember($operand.MetadataToken.ToInt32())
        }
        $inputIL.Add([HarmonyLib.CodeInstruction]::new($opcodes[$instruction.OpCode.Code.ToString()], $operand))
    }
    $arguments = [object[]]@(,$inputIL)
    if ($patch -eq 'ExtendObjectCheck') { $arguments += $gameModule.ResolveMethod($nativeMethod.MetadataToken.ToInt32()) }
    $patched = $policy.GetMethod($patch, $static).Invoke($null, $arguments)
    $matches = @($patched | Where-Object {
        $_.opcode -eq [Reflection.Emit.OpCodes]::Call -and $_.operand -is [Reflection.MethodInfo] -and
            $_.operand.DeclaringType -eq $policy -and $_.operand.Name -eq $replacement
    })
    if ($matches.Count -ne $expected) { throw "$($nativeMethod.FullName) expected $expected calls to $replacement, found $($matches.Count)." }
    if ($patch -eq 'SplitSchedule' -and $matches[0].operand.GetGenericArguments()[0].Name -ne 'UpdateNavigationJob') {
        throw 'The schedule wrapper must receive the original game navigation job.'
    }
}

try {
    $iterator = $gameIL.GetType('Game.Simulation.CarLaneSpeedIterator')
    $objectSites = @{ CheckSpace=6; CheckOverlapSpace=4; CheckParkingLane=2; CheckCurrentLane=2; CheckOverlappingLanes=2 }
    $objectCount = 0
    $signalCount = 0
    foreach ($method in $iterator.Methods) {
        if ($objectSites.ContainsKey($method.Name)) {
            $count = $objectSites[$method.Name]
            Invoke-Transpiler $method ExtendObjectCheck IgnoreLaneObject $count
            $objectCount += $count
        } elseif ($method.Name -in 'IterateFirstLane','IterateNextLane') {
            $count = if ($method.Parameters.Count -eq 10) { 1 } else { 2 }
            Invoke-Transpiler $method ReadApproachSignal SignalForVehicle $count
            $signalCount += $count
        }
    }
    if ($objectCount -ne 18 -or $signalCount -ne 5) { throw 'Game lane navigation methods changed.' }
    $nav = $gameIL.GetType('Game.Simulation.CarNavigationSystem')
    Invoke-Transpiler ($nav.Methods | Where-Object Name -eq OnUpdate) SplitSchedule Schedule 1

    $emergencyType = $modIL.GetType($policy.FullName)
    $wrapper = $emergencyType.NestedTypes | Where-Object Name -like 'ServiceNavigationJob*'
    $invoke = ($wrapper.Methods | Where-Object Name -eq Execute).Body
    $nativeJob = $nav.NestedTypes | Where-Object Name -eq UpdateNavigationJob
    if (!($nativeJob.CustomAttributes | Where-Object { $_.AttributeType.FullName -eq 'Unity.Burst.BurstCompileAttribute' }) -or
        ($wrapper.CustomAttributes | Where-Object { $_.AttributeType.FullName -eq 'Unity.Burst.BurstCompileAttribute' }) -or
        !($invoke.Instructions | Where-Object { $_.Operand -like '*Unity.Entities.IJobChunk::Execute(*' }) -or
        !($invoke.ExceptionHandlers | Where-Object HandlerType -eq 'Finally')) { throw 'The managed worker no longer wraps native navigation with scoped cleanup.' }
    $scheduling = ($emergencyType.Methods | Where-Object Name -eq Schedule).Body.Instructions
    $scheduleCalls = @($scheduling | Where-Object { $_.Operand -like '*JobChunkExtensions::ScheduleParallel<*' })
    if (!($scheduleCalls | Where-Object { $_.Operand -like '*ScheduleParallel<T>*' }) -or
        !($scheduleCalls | Where-Object { $_.Operand -like '*ScheduleParallel<*ServiceNavigationJob*' })) { throw 'Missing ordinary or managed service scheduler.' }
    $entry = ($modIL.GetType('CivicServiceTraffic.Mod').Methods | Where-Object Name -eq OnLoad).Body.Instructions
    if (!($entry | Where-Object { $_.Operand -like '*EmergencyNavigation::Install(*' })) { throw 'The mod does not install emergency navigation.' }
} finally {
    $gameIL.Dispose()
    $modIL.Dispose()
}
Write-Output 'Verified service dispatch eligibility, 40 signal scenarios, native priorities, 18 road-object checks, 5 signal reads, and native/managed scheduling.'
