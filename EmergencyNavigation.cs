using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Threading;
using Game.Net;
using Game.Simulation;
using Game.Vehicles;
using HarmonyLib;
using Unity.Burst.Intrinsics;
using Unity.Collections;
using Unity.Entities;
using Unity.Jobs;
using UnityEngine;

namespace CivicServiceTraffic
{
    internal static class EmergencyNavigation
    {
        private static readonly Type[] Services = { typeof(Ambulance), typeof(FireEngine), typeof(PoliceCar) };
        private static readonly ConditionalWeakTable<CarNavigationSystem, Queries> QueriesBySystem =
            new ConditionalWeakTable<CarNavigationSystem, Queries>();
        private delegate EntityQuery CreateQuery(CarNavigationSystem system, EntityQueryDesc[] descriptions);
        private static readonly CreateQuery GetQuery = (CreateQuery)Delegate.CreateDelegate(typeof(CreateQuery),
            AccessTools.Method(typeof(ComponentSystemBase), "GetEntityQuery", new[] { typeof(EntityQueryDesc[]) }));
        private static readonly MethodInfo EntityEquals = AccessTools.Method(typeof(Entity), "op_Equality");
        private static readonly FieldInfo SelfField = AccessTools.Field(typeof(CarLaneSpeedIterator), "m_Entity");
        private static readonly FieldInfo SignalField = AccessTools.Field(typeof(LaneSignal), "m_Signal");
        [ThreadStatic] private static LookupContext context;
        [ThreadStatic] private static bool inServiceChunk;
        [ThreadStatic] private static Entity lastVehicle;
        [ThreadStatic] private static bool lastResponding;
        private static int roadLogged, signalLogged;

        internal static void Install(Harmony harmony)
        {
            var native = AccessTools.Inner(typeof(CarNavigationSystem), "UpdateNavigationJob");
            var wrapper = typeof(ServiceNavigationJob<>).MakeGenericType(native);
            AccessTools.Method(typeof(JobChunkExtensions), "EarlyJobInit").MakeGenericMethod(wrapper).Invoke(null, null);

            var laneMethods = AccessTools.GetDeclaredMethods(typeof(CarLaneSpeedIterator));
            foreach (var method in laneMethods.Where(m => m.Name == "CheckSpace" || m.Name == "CheckOverlapSpace" ||
                m.Name == "CheckParkingLane" || m.Name == "CheckCurrentLane" || m.Name == "CheckOverlappingLanes"))
                harmony.Patch(method, transpiler: Hook(nameof(ExtendObjectCheck)));
            foreach (var method in laneMethods.Where(m => m.Name == "IterateFirstLane" || m.Name == "IterateNextLane"))
                harmony.Patch(method, transpiler: Hook(nameof(ReadApproachSignal)));
            harmony.Patch(AccessTools.Method(typeof(VehicleCollisionIterator), "CheckCollision"),
                prefix: Hook(nameof(CheckCollision)));
            harmony.Patch(AccessTools.Method(typeof(CarNavigationSystem), "OnCreate"),
                postfix: Hook(nameof(InitializeQueries)));
            harmony.Patch(AccessTools.Method(typeof(CarNavigationSystem), "OnUpdate"),
                transpiler: Hook(nameof(SplitSchedule)));
        }

        private static HarmonyMethod Hook(string name) => new HarmonyMethod(typeof(EmergencyNavigation), name);

        internal static bool IsResponding(CarFlags flags, PoliceCarFlags state) =>
            (flags & CarFlags.Emergency) != 0 && (state & (PoliceCarFlags.Returning | PoliceCarFlags.AtTarget |
            PoliceCarFlags.Disembarking | PoliceCarFlags.Cancelled | PoliceCarFlags.Disabled)) == 0;

        internal static bool IsResponding(CarFlags flags, FireEngineFlags state) =>
            (flags & CarFlags.Emergency) != 0 && (state & (FireEngineFlags.Returning | FireEngineFlags.Extinguishing |
            FireEngineFlags.Rescueing | FireEngineFlags.Disabled)) == 0;

        internal static bool IsResponding(CarFlags flags, AmbulanceFlags state)
        {
            if ((flags & CarFlags.Emergency) == 0 || (state & (AmbulanceFlags.AtTarget |
                AmbulanceFlags.Disembarking | AmbulanceFlags.Disabled)) != 0) return false;
            const AmbulanceFlags criticalTrip = AmbulanceFlags.Transporting | AmbulanceFlags.Critical;
            return (state & (AmbulanceFlags.Transporting | AmbulanceFlags.Returning)) == 0 ||
                (state & criticalTrip) == criticalTrip;
        }

        private struct LookupContext
        {
            [ReadOnly] public ComponentLookup<Car> Cars;
            [ReadOnly] public ComponentLookup<Train> Trains;
            [ReadOnly] public ComponentLookup<Controller> Controllers;
            [ReadOnly] public ComponentLookup<PoliceCar> Police;
            [ReadOnly] public ComponentLookup<FireEngine> Fire;
            [ReadOnly] public ComponentLookup<Ambulance> Ambulances;

            public LookupContext(CarNavigationSystem system)
            {
                Cars = system.GetComponentLookup<Car>(true);
                Trains = system.GetComponentLookup<Train>(true);
                Controllers = system.GetComponentLookup<Controller>(true);
                Police = system.GetComponentLookup<PoliceCar>(true);
                Fire = system.GetComponentLookup<FireEngine>(true);
                Ambulances = system.GetComponentLookup<Ambulance>(true);
            }
        }

        private static bool IsResponding(Entity self)
        {
            if (!inServiceChunk) return false;
            if (self == lastVehicle) return lastResponding;
            lastVehicle = self;
            lastResponding = context.Cars.TryGetComponent(self, out var car) &&
                (car.m_Flags & CarFlags.Emergency) != 0 &&
                ((context.Ambulances.TryGetComponent(self, out var ambulance) && IsResponding(car.m_Flags, ambulance.m_State)) ||
                 (context.Fire.TryGetComponent(self, out var fire) && IsResponding(car.m_Flags, fire.m_State)) ||
                 (context.Police.TryGetComponent(self, out var police) && IsResponding(car.m_Flags, police.m_State)));
            return lastResponding;
        }

        private static bool IgnoreRoadVehicle(Entity other, Entity self)
        {
            if (other == self || !IsResponding(self)) return false;
            if (context.Controllers.TryGetComponent(other, out var controller) && controller.m_Controller != Entity.Null)
                other = controller.m_Controller;
            bool roadVehicle = other != self && context.Cars.HasComponent(other) && !context.Trains.HasComponent(other);
            if (roadVehicle && Volatile.Read(ref roadLogged) == 0 && Interlocked.Exchange(ref roadLogged, 1) == 0)
                Debug.Log($"[CivicServiceTraffic] Emergency navigation ignored a road vehicle: responder={self} obstacle={other}");
            return roadVehicle;
        }

        private static bool IgnoreLaneObject(Entity other, Entity self) => other == self || IgnoreRoadVehicle(other, self);

        private static bool CheckCollision(ref VehicleCollisionIterator __instance, Entity __0) =>
            !IgnoreRoadVehicle(__0, __instance.m_Entity);

        private static LaneSignalType SignalForVehicle(LaneSignal signal, ref CarLaneSpeedIterator iterator)
        {
            if ((signal.m_Flags & LaneSignalFlags.Physical) != 0 || !IsResponding(iterator.m_Entity) ||
                signal.m_Signal == LaneSignalType.None || signal.m_Signal == LaneSignalType.Go) return signal.m_Signal;
            if (Volatile.Read(ref signalLogged) == 0 && Interlocked.Exchange(ref signalLogged, 1) == 0)
                Debug.Log($"[CivicServiceTraffic] Emergency navigation passed a road signal: responder={iterator.m_Entity} signal={signal.m_Signal}");
            return LaneSignalType.Go;
        }

        private static IEnumerable<CodeInstruction> ExtendObjectCheck(IEnumerable<CodeInstruction> source, MethodBase __originalMethod)
        {
            // Each lane-object loop skips the vehicle itself and its trailers. Extend precisely
            // those skip branches, before braking, lane reservations and overlap tests use the object.
            var code = source.ToList();
            int matches = 0;
            for (int i = 1; i + 1 < code.Count; i++)
            {
                if (!code[i - 1].LoadsField(SelfField) || !code[i].Calls(EntityEquals) ||
                    (code[i + 1].opcode != OpCodes.Brtrue && code[i + 1].opcode != OpCodes.Brtrue_S)) continue;
                code[i].operand = AccessTools.Method(typeof(EmergencyNavigation), nameof(IgnoreLaneObject));
                matches++;
            }
            int expected = __originalMethod.Name == "CheckSpace" ? 6 : __originalMethod.Name == "CheckOverlapSpace" ? 4 : 2;
            if (matches != expected) throw new InvalidOperationException($"Unexpected {__originalMethod.Name} lane-object comparisons ({matches}).");
            return code;
        }

        private static IEnumerable<CodeInstruction> ReadApproachSignal(IEnumerable<CodeInstruction> source)
        {
            int matches = 0;
            foreach (var instruction in source)
            {
                if (instruction.LoadsField(SignalField))
                {
                    // Stack contains the local copy of this approach's LaneSignal.
                    instruction.opcode = OpCodes.Ldarg_0;
                    instruction.operand = null;
                    yield return instruction;
                    yield return new CodeInstruction(OpCodes.Call, AccessTools.Method(typeof(EmergencyNavigation), nameof(SignalForVehicle)));
                    matches++;
                }
                else yield return instruction;
            }
            if (matches == 0) throw new InvalidOperationException("Missing navigation approach signal read.");
        }

        private sealed class Queries
        {
            public readonly EntityQuery Ordinary, ServicesOnly;
            public readonly SimulationSystem Simulation;

            public Queries(CarNavigationSystem system, EntityQuery original)
            {
                var ordinary = original.GetEntityQueryDescs();
                var services = original.GetEntityQueryDescs();
                if (ordinary.Length != 1 || ordinary[0].Any.Length != 0)
                    throw new InvalidOperationException("Unexpected car navigation query layout.");
                var serviceTypes = Services.Select(t => ComponentType.ReadOnly(t)).ToArray();
                ordinary[0].None = ordinary[0].None.Concat(serviceTypes).ToArray();
                services[0].Any = serviceTypes;
                Ordinary = GetQuery(system, ordinary);
                ServicesOnly = GetQuery(system, services);
                Simulation = system.World.GetExistingSystemManaged<SimulationSystem>();
                // Register the additional read dependencies before CarNavigationSystem obtains its input handle.
                _ = new LookupContext(system);
            }
        }

        private static void InitializeQueries(CarNavigationSystem __instance, EntityQuery ___m_VehicleQuery)
        {
            QueriesBySystem.Add(__instance, new Queries(__instance, ___m_VehicleQuery));
        }

        private static IEnumerable<CodeInstruction> SplitSchedule(IEnumerable<CodeInstruction> source)
        {
            int matches = 0;
            foreach (var instruction in source)
            {
                if (instruction.operand is MethodInfo m && m.DeclaringType == typeof(JobChunkExtensions) &&
                    m.Name == nameof(JobChunkExtensions.ScheduleParallel) &&
                    m.GetGenericArguments()[0].DeclaringType == typeof(CarNavigationSystem))
                {
                    instruction.opcode = OpCodes.Ldarg_0;
                    instruction.operand = null;
                    yield return instruction;
                    yield return new CodeInstruction(OpCodes.Call, AccessTools.Method(typeof(EmergencyNavigation),
                        nameof(Schedule)).MakeGenericMethod(m.GetGenericArguments()));
                    matches++;
                }
                else yield return instruction;
            }
            if (matches != 1) throw new InvalidOperationException("Expected one car navigation job.");
        }

        private static JobHandle Schedule<T>(T native, EntityQuery original, JobHandle dependency, CarNavigationSystem system)
            where T : struct, IJobChunk
        {
            if (!QueriesBySystem.TryGetValue(system, out var queries))
            {
                // The world can predate mod activation. The first dependency acquisition for these
                // types completes outstanding writers when adding them to the system's read set.
                queries = new Queries(system, original);
                QueriesBySystem.Add(system, queries);
            }
            if (queries.ServicesOnly.IsEmptyIgnoreFilter) return native.ScheduleParallel(original, dependency);
            var frame = new UpdateFrame(queries.Simulation.frameIndex % 16);
            queries.Ordinary.SetSharedComponentFilter(frame);
            queries.ServicesOnly.SetSharedComponentFilter(frame);
            var serviceJob = new ServiceNavigationJob<T> { Native = native, Lookups = new LookupContext(system) };
            // Jobs share native writers and component handles. A chain keeps their dependencies valid.
            var ordinary = native.ScheduleParallel(queries.Ordinary, dependency);
            return serviceJob.ScheduleParallel(queries.ServicesOnly, ordinary);
        }

        // Intentionally managed. Calling Execute from this wrapper uses the patched Mono methods,
        // while the original job producer still executes compiled Burst code for regular traffic.
        private struct ServiceNavigationJob<T> : IJobChunk where T : struct, IJobChunk
        {
            public T Native;
            public LookupContext Lookups;

            public void Execute(in ArchetypeChunk chunk, int index, bool useEnabledMask, in v128 enabledMask)
            {
                context = Lookups;
                lastVehicle = Entity.Null;
                lastResponding = false;
                inServiceChunk = true;
                try { Native.Execute(in chunk, index, useEnabledMask, in enabledMask); }
                finally
                {
                    inServiceChunk = false;
                    context = default;
                }
            }
        }
    }
}
