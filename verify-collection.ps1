param([string]$GamePath = "${env:ProgramFiles(x86)}\Steam\steamapps\common\Cities Skylines II")

$ErrorActionPreference = 'Stop'
$managed = Join-Path $GamePath 'Cities2_Data/Managed'
$dist = Join-Path $PSScriptRoot 'dist/CivicServiceTraffic'
foreach ($name in 'Unity.Mathematics','Unity.Collections','Unity.Entities','UnityEngine.CoreModule','Game','Colossal.Mono.Cecil') {
    $null = [Reflection.Assembly]::LoadFrom((Join-Path $managed "$name.dll"))
}
$null = [Reflection.Assembly]::LoadFrom((Join-Path $dist '0Harmony.dll'))
$dll = Join-Path $dist 'CivicServiceTraffic.dll'
$type = [Reflection.Assembly]::LoadFrom($dll).GetType('CivicServiceTraffic.CollectionPrioritySystem', $true)
$static = [Reflection.BindingFlags]'Static,NonPublic'
$instance = [Reflection.BindingFlags]'Instance,NonPublic'
$mailScore = $type.GetMethod('MailScore', $static).CreateDelegate([Func[int,int,uint32,single]])
$mailPriority = $type.GetMethod('MailVehiclePriority', $static).CreateDelegate([Func[single,int,uint16]])
$score = $type.GetMethod('UpdateDemand', $static)
$store = $type.GetNestedType('Demand', [Reflection.BindingFlags]'NonPublic')
$demand = $store.GetConstructor($instance, $null, [type[]]@([string]), $null).Invoke([object[]]@('test'))
$store.GetField('LoggedPriority', $instance).SetValue($demand, $true)
$scores = $store.GetField('Scores', $instance).GetValue($demand)
$entity = [Unity.Entities.Entity]::Null

function Assert-Equal($actual, $expected, [string]$case) {
    if ($actual -ne $expected) { throw "$case expected $expected, got $actual." }
}

# Cities saved with 2.1 store this assembly-qualified system name alongside its mail wait data.
Assert-Equal $type.AssemblyQualifiedName 'CivicServiceTraffic.CollectionPrioritySystem, CivicServiceTraffic, Version=2.1.0.0, Culture=neutral, PublicKeyToken=null' 'Existing city mail-state identity'

$collect = [Game.Simulation.PostVanRequestFlags]::Collect
$deliver = [Game.Simulation.PostVanRequestFlags]::Deliver
$producer = [Game.Buildings.MailProducer]::new()
$producer.receivingMail = 49
$producer.mailDelivered = $true
Assert-Equal $producer.m_ReceivingMail (32768 + 49) 'Native delivery marker shares the quantity field'
Assert-Equal $producer.receivingMail 49 'Delivery status is excluded from the service quantity'
function Assert-Greater($higher, $lower, [string]$case) {
    if (!($higher -gt $lower)) { throw "$case expected $higher to exceed $lower." }
}

# Compare requests competing for the same van, then check the integer field the native AI reads.
$full = $mailScore.Invoke(100,100,0)
$sixHours = [uint32]([Game.Simulation.TimeSystem]::kTicksPerDay / 4)
Assert-Equal ($mailScore.Invoke(50,100,0)) ($mailScore.Invoke(100,200,0)) 'Same fill fraction across capacities'
Assert-Equal ($mailScore.Invoke(110,100,0)) $full 'Overflow quantity cannot inflate fill fraction'
$oldLow = $mailScore.Invoke(6,100,$sixHours)
Assert-Greater $oldLow $full 'Small delayed request outranks a fresh full request'
Assert-Greater ($mailPriority.Invoke($oldLow,6)) ($mailPriority.Invoke($full,100)) 'Waiting order survives the native integer conversion'
$previous = 0
foreach ($amount in 6,20,51,52,53,54,80,100) {
    $scoreValue = $mailScore.Invoke($amount,100,0)
    $priorityValue = $mailPriority.Invoke($scoreValue,$amount)
    Assert-Greater $priorityValue $previous "Continuous queue priority at $amount"
    $previous = $priorityValue
}
Assert-Greater ($mailScore.Invoke(40,100,$sixHours)) ($mailScore.Invoke(40,100,($sixHours/2))) 'Simulated wait increases reverse-route score'
Assert-Equal ($mailPriority.Invoke(0,8)) 8 'No premium for ineligible requests'
Assert-Equal ($mailPriority.Invoke(0,0)) 0 'Cleared mail loses its old premium'
Assert-Equal ($mailPriority.Invoke(0,70000)) 65535 'Native quantity fits UInt16'
$longWait = $mailScore.Invoke(100,100,[uint32]::MaxValue)
if (!($longWait -ge $full -and $longWait -le 1)) { throw "Unbounded wait score $longWait." }

$tracker = [Activator]::CreateInstance($type)
$observe = $type.GetMethod('ObserveMail',$instance)
$finish = $type.GetMethod('FinishMailScan',$instance)
$site = [Unity.Entities.Entity]::new()
$site.Index = 37
$site.Version = 1
function Read-Score($tracker, $direction, [int]$amount, [uint32]$frame) {
    return $observe.Invoke($tracker, [object[]]@($site,$direction,$amount,100,5,$frame))
}

# An unchanged collection survives request replacement at the same site. Delivery starts its own clock.
Assert-Equal (Read-Score $tracker $collect 5 100) ($mailScore.Invoke(5,100,0)) 'Native minimum is eligible'
Assert-Equal (Read-Score $tracker $deliver 4 100) 0 'Below native minimum'
$finish.Invoke($tracker,$null)
Assert-Equal (Read-Score $tracker $collect 5 100) ($mailScore.Invoke(5,100,0)) 'Paused simulation'
$finish.Invoke($tracker,$null)
Assert-Equal (Read-Score $tracker $collect 6 (100+$sixHours)) $oldLow 'Collection grows while waiting'
Assert-Equal (Read-Score $tracker $deliver 6 (100+$sixHours)) ($mailScore.Invoke(6,100,0)) 'Independent delivery'
$finish.Invoke($tracker,$null)

# Exercise the game's IWriter/IReader contracts against a second instance of the built system.
Add-Type @'
using System;
using System.Collections.Generic;
using System.Reflection;
public class MailWaitStream : DispatchProxy
{
    public Queue<object> Values;
    protected override object Invoke(MethodInfo method, object[] args)
    {
        if (method.Name == "Write") Values.Enqueue(args[0]);
        else if (method.Name == "Read") args[0] = Values.Dequeue();
        else throw new NotSupportedException(method.Name);
        return null;
    }
}
'@
$writerType = [Colossal.Serialization.Entities.IWriter]
$readerType = [Colossal.Serialization.Entities.IReader]
$writer = [Reflection.DispatchProxy]::Create($writerType,[MailWaitStream])
$reader = [Reflection.DispatchProxy]::Create($readerType,[MailWaitStream])
$writer.Values = [Collections.Generic.Queue[object]]::new()
$reader.Values = $writer.Values
$type.GetMethod('Serialize').MakeGenericMethod($writerType).Invoke($tracker,[object[]]@($writer))
$tracker = [Activator]::CreateInstance($type)
$type.GetMethod('Deserialize').MakeGenericMethod($readerType).Invoke($tracker,[object[]]@($reader))
Assert-Equal $reader.Values.Count 0 'Save read consumed all records'
Assert-Equal (Read-Score $tracker $collect 6 (100+$sixHours)) $oldLow 'Wait survives save and reload'
Assert-Equal (Read-Score $tracker $deliver 6 (100+$sixHours)) ($mailScore.Invoke(6,100,0)) 'Saved directions retain distinct ages'
$finish.Invoke($tracker,$null)
Assert-Equal (Read-Score $tracker $collect 5 (101+$sixHours)) ($mailScore.Invoke(5,100,0)) 'Serviced quantity resets wait'
$finish.Invoke($tracker,$null)
Assert-Equal (Read-Score $tracker $deliver 6 (102+$sixHours)) ($mailScore.Invoke(6,100,0)) 'Missing request clears only its direction'
Assert-Equal (Read-Score $tracker $collect 0 (102+$sixHours)) 0 'Serviced building is ineligible'
$finish.Invoke($tracker,$null)
$null = Read-Score $tracker $collect 5 ([uint32]::MaxValue-5)
$finish.Invoke($tracker,$null)
Assert-Equal (Read-Score $tracker $collect 5 3) ($mailScore.Invoke(5,100,9)) 'Wait across simulation-frame wrap'

# The reflected call uses the release DLL, a real Entity key and the real score map. Suppress its one-time Unity log.
function Assert-Priority([int]$old, [int]$amount, [int]$limit, [int]$nativeMax, [int]$fieldMax,
    [bool]$urgent, [int]$expected, [string]$case) {
    $scores.Clear()
    $actual = $score.Invoke($null, [object[]]@($demand,$entity,$entity,$old,$amount,$limit,$nativeMax,$fieldMax,$urgent))
    Assert-Equal $actual $expected $case
    Assert-Equal $scores.ContainsKey($entity) $urgent "$case route eligibility"
    if ($urgent) { return $scores[$entity] }
}
$null = Assert-Priority 10 1 80 100 ([int]::MaxValue) $false 10 'Ordinary garbage'
$null = Assert-Priority 80 90 80 100 ([int]::MaxValue) $true 190 'Garbage warning'
$null = Assert-Priority 190 30 80 100 ([int]::MaxValue) $false 30 'Garbage relief'
$null = Assert-Priority 3 ([int]::MaxValue) 1 ([int]::MaxValue) ([int]::MaxValue) $true ([int]::MaxValue) 'Garbage Int32 saturation'

function Get-IL($module, [string]$typeName, [string]$methodName) {
    $method = @($module.GetType($typeName).Methods | Where-Object Name -eq $methodName)
    if ($method.Count -ne 1) { throw "Expected one $typeName.$methodName method." }
    return ($method[0].Body.Instructions | ForEach-Object ToString) -join "`n"
}
function Assert-Calls([string]$il, [string[]]$parts) {
    foreach ($part in $parts) { if (!$il.Contains($part)) { throw "Missing IL reference to $part." } }
}
$game = [Colossal.Mono.Cecil.ModuleDefinition]::ReadModule((Join-Path $managed 'Game.dll'))
$mod = [Colossal.Mono.Cecil.ModuleDefinition]::ReadModule($dll)
try {
    $complete = Get-IL $game 'Game.Simulation.PathfindSetupSystem' 'CompleteSetup'
    $submit = 'Game.Pathfind.PathfindQueueSystem::Enqueue(Game.Pathfind.PathfindAction,Unity.Entities.Entity,Unity.Jobs.JobHandle,System.UInt32,System.Object,System.Boolean)'
    Assert-Calls $complete @('Unity.Jobs.JobHandle::Complete()', 'Game.Pathfind.PathfindActionData::m_EndTargets', $submit)
    if ($complete.IndexOf('Unity.Jobs.JobHandle::Complete()') -ge $complete.IndexOf($submit) -or
        ([regex]::Matches($complete,[regex]::Escape($submit))).Count -ne 1) { throw 'Native submission fence changed.' }
    foreach ($service in 'GarbageTruck','PostVan') {
        $call = if ($service -eq 'PostVan') { 'PostVanRequest' } else { 'GarbageCollectionRequest' }
        $vehicle = Get-IL $game "Game.Simulation.${service}AISystem/${service}TickJob" 'CheckServiceDispatches'
        Assert-Calls $vehicle @("Game.Simulation.${call}::m_Priority")
    }
    foreach ($facility in 'GarbageFacility','PostFacility') {
        $tick = Get-IL $game "Game.Simulation.${facility}AISystem/${facility}TickJob" 'Tick'
        Assert-Calls $tick @('DynamicBuffer`1<Game.Simulation.ServiceDispatch>::get_Item','DynamicBuffer`1<Game.Simulation.ServiceDispatch>::RemoveAt')
    }
    foreach ($job in 'GarbagePathfindSetup/GarbageCollectorRequestsJob','PostServicePathfindSetup/PostVanRequestsJob') {
        $targets = Get-IL $game "Game.Simulation.$job" 'Execute'
        Assert-Calls $targets @('Game.Areas.AreaUtils::CheckServiceDistrict','::FindTargets(Unity.Entities.Entity,Unity.Entities.Entity')
    }
    $n = $type.FullName
    Assert-Calls (Get-IL $mod $n 'RefreshGarbage') @('GarbageProducer::m_Flags', 'ServiceRequest::m_Flags', '::UpdateDemand(')
    $mailIL = Get-IL $mod $n 'RefreshMail'
    Assert-Calls $mailIL @('ServiceRequest::m_Flags','PostVanRequest::m_Flags','MailProducer::m_SendingMail',
        'MailProducer::get_receivingMail()', 'MailBox::m_MailAmount','MailBoxData::m_MailCapacity','::ObserveMail(', '::FinishMailScan(', '::MailVehiclePriority(')
    foreach ($direction in @(@($collect, 'MailProducer::m_SendingMail'), @($deliver, 'MailProducer::get_receivingMail()'))) {
        $beforeRead = $mailIL.Substring(0,$mailIL.IndexOf($direction[1]))
        $directionCheck = $beforeRead.Substring($beforeRead.LastIndexOf('PostVanRequest::m_Flags'))
        Assert-Calls $directionCheck @("ldc.i4.$([int]$direction[0])", ': and')
    }
    Assert-Calls (Get-IL $mod $n 'ObserveMail') @('::MailScore(')
    Assert-Calls (Get-IL $mod $n 'Enqueue') @('::WeightTargets(', $submit)
    Assert-Calls (Get-IL $mod $n 'WeightTargets') @('::m_EndTargets', '::m_DestinationType','PathTarget::m_Cost')
    Assert-Calls (Get-IL $mod $n 'BeforeFacilityUpdate') @('OrderQueues<Game.Simulation.GarbageCollectionRequest>','OrderQueues<Game.Simulation.PostVanRequest>')
    Assert-Calls (Get-IL $mod 'CivicServiceTraffic.Mod' 'OnLoad') @('CollectionPrioritySystem::Install(', 'UpdateAt<CivicServiceTraffic.CollectionPrioritySystem>')
} finally { $game.Dispose(); $mod.Dispose() }
Write-Output 'Passed garbage priority, adaptive mail scoring, independent waits, save round-trip and native dispatch integration checks.'
