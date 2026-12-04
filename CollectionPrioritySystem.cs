using System;
using System.Collections.Generic;
using System.Reflection.Emit;
using Game;
using Game.Buildings;
using Game.Common;
using Game.Pathfind;
using Game.Prefabs;
using Game.SceneFlow;
using Game.Simulation;
using HarmonyLib;
using Unity.Collections;
using Unity.Entities;
using Unity.Jobs;
using UnityEngine;
using Temp = Game.Tools.Temp;

namespace CivicServiceTraffic
{
    public sealed partial class CollectionPrioritySystem : GameSystemBase
    {
        // The native reverse search already adds up to 30 units of random endpoint cost.
        private const float MaximumCostDifference = 120f;
        private readonly Demand garbage = new Demand("garbage");
        private readonly Demand mail = new Demand("mail");
        private EntityQuery garbageRequests, mailRequests, garbageParameters, postParameters;
        private EntityQuery garbageFacilities, postOffices;

        private sealed class Demand
        {
            internal readonly string Name;
            internal readonly Dictionary<Entity, float> Scores = new Dictionary<Entity, float>();
            internal bool LoggedPriority, LoggedRoute, LoggedQueue;

            internal Demand(string name) { Name = name; }
            internal void Reset()
            {
                Scores.Clear();
                LoggedPriority = LoggedRoute = LoggedQueue = false;
            }
            internal float Score(Entity request) => Scores.TryGetValue(request, out var score) ? score : 0f;
        }

        internal static void Install(Harmony harmony)
        {
            harmony.Patch(AccessTools.DeclaredMethod(typeof(PathfindSetupSystem), "CompleteSetup"),
                transpiler: new HarmonyMethod(typeof(CollectionPrioritySystem), nameof(WeightCompletedSearches)));
            var queuePrefix = new HarmonyMethod(typeof(CollectionPrioritySystem), nameof(BeforeFacilityUpdate));
            harmony.Patch(AccessTools.DeclaredMethod(typeof(GarbageFacilityAISystem), "OnUpdate"), prefix: queuePrefix);
            harmony.Patch(AccessTools.DeclaredMethod(typeof(PostFacilityAISystem), "OnUpdate"), prefix: queuePrefix);
        }

        protected override void OnCreate()
        {
            base.OnCreate();
            simulation = World.GetOrCreateSystemManaged<SimulationSystem>();
            garbageRequests = Requests<GarbageCollectionRequest>();
            mailRequests = Requests<PostVanRequest>();
            garbageFacilities = Facilities<Game.Buildings.GarbageFacility>();
            postOffices = Facilities<Game.Buildings.PostFacility>();
            garbageParameters = GetEntityQuery(ComponentType.ReadOnly<GarbageParameterData>());
            postParameters = GetEntityQuery(ComponentType.ReadOnly<PostConfigurationData>());
        }

        private EntityQuery Requests<T>() where T : unmanaged, IComponentData =>
            GetEntityQuery(new EntityQueryDesc {
                All = new[] { ComponentType.ReadWrite<T>(), ComponentType.ReadOnly<ServiceRequest>() },
                None = new[] { ComponentType.ReadOnly<Deleted>(), ComponentType.ReadOnly<Temp>() }
            });

        private EntityQuery Facilities<T>() where T : unmanaged, IComponentData =>
            GetEntityQuery(new EntityQueryDesc {
                All = new[] { ComponentType.ReadOnly<T>(), ComponentType.ReadWrite<ServiceDispatch>() },
                None = new[] { ComponentType.ReadOnly<Deleted>(), ComponentType.ReadOnly<Temp>() }
            });

        public override int GetUpdateInterval(SystemUpdatePhase phase) => 64;

        protected override void OnGamePreload(Colossal.Serialization.Entities.Purpose purpose, GameMode mode)
        {
            base.OnGamePreload(purpose, mode);
            garbage.Reset();
            mail.Reset();
            SetDefaults(default);
        }

        protected override void OnUpdate()
        {
            garbage.Scores.Clear();
            mail.Scores.Clear();
            if (!GameManager.instance.gameMode.IsGame()) return;
            if (garbageParameters.TryGetSingleton(out GarbageParameterData trash)) RefreshGarbage(trash);
            if (postParameters.TryGetSingleton(out PostConfigurationData post)) RefreshMail(post);
        }

        private void RefreshGarbage(GarbageParameterData parameters)
        {
            garbageRequests.CompleteDependency();
            EntityManager.CompleteDependencyBeforeRO<GarbageProducer>();
            var services = GetComponentTypeHandle<ServiceRequest>(true);
            var calls = GetComponentLookup<GarbageCollectionRequest>(false);
            var producers = GetComponentLookup<GarbageProducer>(true);
            var entityType = GetEntityTypeHandle();
            var callType = GetComponentTypeHandle<GarbageCollectionRequest>(true);
            using (var chunks = garbageRequests.ToArchetypeChunkArray(Allocator.Temp))
            {
                foreach (var chunk in chunks)
                {
                    var requests = chunk.GetNativeArray(entityType);
                    var requestData = chunk.GetNativeArray(ref callType);
                    var serviceData = chunk.GetNativeArray(ref services);
                    for (int i = 0; i < requests.Length; i++)
                    {
                        if ((serviceData[i].m_Flags & ServiceRequestFlags.Reversed) != 0) continue;
                        var request = requests[i];
                        var call = requestData[i];
                        if (!producers.TryGetComponent(call.m_Target, out var producer) ||
                            (producer.m_CollectionRequest != Entity.Null && producer.m_CollectionRequest != request)) continue;
                        bool urgent = producer.m_Garbage > 0 && (producer.m_Flags & GarbageProducerFlags.GarbagePilingUpWarning) != 0;
                        int priority = UpdateDemand(garbage, request, call.m_Target, call.m_Priority, producer.m_Garbage,
                            parameters.m_WarningGarbageLimit, parameters.m_MaxGarbageAccumulation, int.MaxValue, urgent);
                        if (priority == call.m_Priority) continue;
                        call.m_Priority = priority;
                        calls[request] = call;
                    }
                }
            }
        }

        private static int UpdateDemand(Demand demand, Entity request, Entity building, int oldPriority,
            int amount, int threshold, int nativeMaximum, int fieldMaximum, bool urgent)
        {
            nativeMaximum = Math.Max(1, nativeMaximum);
            if (!urgent)
            {
                // Native priorities are quantities. A saved priority in our higher band can be restored
                // on the first scan even when the warning cleared before saving or during loading.
                return oldPriority > nativeMaximum ? Math.Min(fieldMaximum, Math.Max(0, amount)) : oldPriority;
            }
            int baseline = Math.Max(1, threshold);
            float severity = Math.Max(0f, 1f - (float)baseline / amount);
            demand.Scores.Add(request, 0.5f + severity * 0.5f);
            int boosted = (int)Math.Min(fieldMaximum, (long)nativeMaximum + amount);
            if (oldPriority != boosted && !demand.LoggedPriority)
            {
                demand.LoggedPriority = true;
                Debug.Log("[CivicServiceTraffic.Priority] " + demand.Name + " building " + building + " request " +
                    request + " amount " + amount + " threshold " + threshold + " vehicle priority " + oldPriority + " -> " + boosted);
            }
            return boosted;
        }

        private static IEnumerable<CodeInstruction> WeightCompletedSearches(IEnumerable<CodeInstruction> instructions)
        {
            var enqueue = AccessTools.Method(typeof(PathfindQueueSystem), "Enqueue",
                new[] { typeof(PathfindAction), typeof(Entity), typeof(JobHandle), typeof(uint), typeof(object), typeof(bool) });
            var wrapper = AccessTools.Method(typeof(CollectionPrioritySystem), nameof(Enqueue));
            int matches = 0;
            foreach (var instruction in instructions)
            {
                if (instruction.Calls(enqueue))
                {
                    instruction.opcode = OpCodes.Call;
                    instruction.operand = wrapper;
                    matches++;
                }
                yield return instruction;
            }
            if (matches != 1) throw new InvalidOperationException("Expected one path submission in CompleteSetup.");
        }

        private static void Enqueue(PathfindQueueSystem queue, PathfindAction action, Entity owner,
            JobHandle dependencies, uint resultFrame, object system, bool highPriority)
        {
            bool isGarbage = system is GarbageCollectorDispatchSystem;
            if (isGarbage || system is PostVanDispatchSystem)
            {
                var priorities = queue.World.GetExistingSystemManaged<CollectionPrioritySystem>();
                if (priorities != null)
                    WeightTargets(action, isGarbage ? priorities.garbage : priorities.mail,
                        isGarbage ? SetupTargetType.GarbageCollectorRequest : SetupTargetType.PostVanRequest);
            }
            queue.Enqueue(action, owner, dependencies, resultFrame, system, highPriority);
        }

        // CompleteSetup has joined the target-producing jobs. The native pathfinder has not taken
        // ownership of these buffers yet. Every endpoint here passed native district, vehicle and service filters.
        private static void WeightTargets(PathfindAction action, Demand demand, SetupTargetType destination)
        {
            if (demand.Scores.Count == 0) return;
            ref var data = ref action.data;
            if (data.m_DestinationType != destination) return;
            var targets = data.m_EndTargets;
            if (targets.Length < 2) return;
            float highest = 0f;
            for (int i = 0; i < targets.Length; i++)
                highest = Math.Max(highest, demand.Score(targets[i].m_Target));
            if (highest == 0f) return;
            for (int i = 0; i < targets.Length; i++)
            {
                var candidate = targets[i];
                float difference = highest - demand.Score(candidate.m_Target);
                if (difference <= 0f) continue;
                float original = candidate.m_Cost;
                candidate.m_Cost += difference * MaximumCostDifference;
                targets[i] = candidate;
                if (demand.LoggedRoute) continue;
                demand.LoggedRoute = true;
                Debug.Log("[CivicServiceTraffic.Priority] " + demand.Name + " reverse search, lower-priority candidate " +
                    candidate.m_Target + " endpoint cost " + original + " -> " + candidate.m_Cost);
            }
        }

        private static void BeforeFacilityUpdate(GameSystemBase __instance)
        {
            var priorities = __instance.World.GetExistingSystemManaged<CollectionPrioritySystem>();
            if (priorities == null) return;
            if (__instance is GarbageFacilityAISystem)
                priorities.OrderQueues<GarbageCollectionRequest>(priorities.garbageFacilities, priorities.garbage);
            else
                priorities.OrderQueues<PostVanRequest>(priorities.postOffices, priorities.mail);
        }

        private void OrderQueues<T>(EntityQuery facilities, Demand demand) where T : unmanaged, IComponentData
        {
            if (demand.Scores.Count == 0) return;
            facilities.CompleteDependency();
            EntityManager.CompleteDependencyBeforeRO<T>();
            var calls = GetComponentLookup<T>(true);
            var dispatches = GetBufferLookup<ServiceDispatch>(false);
            using (var entities = facilities.ToEntityArray(Allocator.Temp))
            {
                foreach (var entity in entities)
                {
                    var queue = dispatches[entity];
                    // Both facility AIs process pending dispatches from index zero. Keep transfer
                    // requests in place and preserve the native order of equal-priority requests.
                    for (int i = 1; i < queue.Length; i++)
                    {
                        var entry = queue[i];
                        float score = demand.Score(entry.m_Request);
                        if (score <= 0f) continue;
                        int position = i;
                        while (position > 0)
                        {
                            var previous = queue[position - 1];
                            if (!calls.HasComponent(previous.m_Request) || demand.Score(previous.m_Request) >= score) break;
                            queue[position--] = previous;
                        }
                        if (position == i) continue;
                        queue[position] = entry;
                        if (demand.LoggedQueue) continue;
                        demand.LoggedQueue = true;
                        Debug.Log("[CivicServiceTraffic.Priority] " + demand.Name + " facility " + entity + " request " +
                            entry.m_Request + " dispatch position " + i + " -> " + position);
                    }
                }
            }
        }
    }
}
