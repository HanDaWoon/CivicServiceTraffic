using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using Game;
using Game.Modding;
using Game.Pathfind;
using Game.Simulation;
using HarmonyLib;
using Unity.Jobs;
using UnityEngine;

[assembly: AssemblyVersion("2.1.0.0")]
[assembly: AssemblyFileVersion("2.2.0.0")]

namespace CivicServiceTraffic
{
    public sealed class Mod : IMod
    {
        private Harmony harmony;
        private delegate JobHandle FindBatch(PathfindSetupSystem system, SetupTargetType targetType,
            ref PathfindSetupSystem.SetupData batch);
        private static MethodInfo findBatchMethod;
        private static FindBatch findBatch;

        public void OnLoad(UpdateSystem updates)
        {
            IJobParallelForExtensions.EarlyJobInit<PickupTargetsJob>();
            IJobParallelForExtensions.EarlyJobInit<ReverseGarbageTargetsJob>();
            harmony = new Harmony("local.cities2.civicservicetraffic");
            try
            {
                findBatchMethod = AccessTools.Method(typeof(PathfindSetupSystem), "FindTargets",
                    new[] { typeof(SetupTargetType), typeof(PathfindSetupSystem.SetupData).MakeByRefType() });
                findBatch = (FindBatch)Delegate.CreateDelegate(typeof(FindBatch), findBatchMethod);
                var schedule = AccessTools.Method(typeof(PathfindSetupSystem), "FindTargets", new[] { typeof(int), typeof(int) });
                harmony.Patch(schedule, transpiler: new HarmonyMethod(typeof(Mod), nameof(ExtendBatch)));
                CollectionPrioritySystem.Install(harmony);
                EmergencyNavigation.Install(harmony);
            }
            catch
            {
                // Harmony applies each target immediately. Undo earlier targets if a later one fails.
                harmony.UnpatchAll(harmony.Id);
                throw;
            }
            updates.UpdateAt<PickupSystem>(SystemUpdatePhase.GameSimulation);
            updates.UpdateAt<CollectionPrioritySystem>(SystemUpdatePhase.GameSimulation);
            updates.UpdateAt<RequestHistorySystem>(SystemUpdatePhase.GameSimulation);
            updates.UpdateAt<RequestStatusUISystem>(SystemUpdatePhase.UIUpdate);
            Debug.Log("[CivicServiceTraffic] Loaded version 2.2.0.");
        }

        private static IEnumerable<CodeInstruction> ExtendBatch(IEnumerable<CodeInstruction> instructions)
        {
            var wrapper = AccessTools.Method(typeof(Mod), nameof(FindTargets));
            int matches = 0;
            foreach (var instruction in instructions)
            {
                if (instruction.Calls(findBatchMethod))
                {
                    instruction.opcode = OpCodes.Call;
                    instruction.operand = wrapper;
                    matches++;
                }
                yield return instruction;
            }
            if (matches != 1) throw new InvalidOperationException("Expected one native path batch in FindTargets.");
        }

        private static JobHandle FindTargets(PathfindSetupSystem system, SetupTargetType targetType,
            ref PathfindSetupSystem.SetupData batch)
        {
            var original = findBatch(system, targetType, ref batch);
            if (targetType != SetupTargetType.CurrentLocation && targetType != SetupTargetType.GarbageCollectorRequest) return original;
            var pickups = system.World.GetExistingSystemManaged<PickupSystem>();
            return pickups == null ? original : pickups.AppendTargets(system, targetType, batch, original);
        }

        public void OnDispose()
        {
            harmony?.UnpatchAll(harmony.Id);
        }
    }
}
