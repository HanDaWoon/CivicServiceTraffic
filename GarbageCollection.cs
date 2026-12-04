using System.Collections.Generic;
using Game.Buildings;
using Game.Common;
using Game.Pathfind;
using Game.Prefabs;
using Game.Simulation;
using Unity.Collections;
using Unity.Entities;
using UnityEngine;
using GarbageTruck = Game.Vehicles.GarbageTruck;
using Temp = Game.Tools.Temp;

namespace CivicServiceTraffic
{
    public sealed partial class PickupSystem
    {
        private const uint GarbageScanInterval = 256;
        private const uint GarbageWait = TimeSystem.kTicksPerDay / 48;
        private SimulationSystem clock;
        private EntityQuery producers;
        private EntityQuery collectionRequests;
        private EntityArchetype collectionArchetype;
        private NativeQueue<PickupTargetsJob.GarbageAccess> garbageAccessResults;
        private NativeList<Pickup> overdueGarbage;
        private EntityQueryMask unassignedGarbage;
        private readonly Dictionary<Entity, GarbageWarning> warnings = new Dictionary<Entity, GarbageWarning>();
        private readonly List<Pickup> garbageRoutes = new List<Pickup>();
        private readonly List<Entity> expiredWarnings = new List<Entity>();
        private readonly List<Entity> warnedBuildings = new List<Entity>();
        private readonly Dictionary<Entity, Entity> directRequestsByBuilding = new Dictionary<Entity, Entity>();
        private bool indexedDirectRequests;
        private uint lastGarbageScan;
        private bool scannedGarbage;

        private sealed class GarbageWarning
        {
            public uint LastProgress, LastSeen;
            public int Amount, Peak;
            public int AccessTargets = -1;
            public int ReverseAccessTargets = -1;
            public RetryBackoff Retry;
            public Entity Request;
            public bool Assisted;
        }

        private void InitializeGarbage()
        {
            clock = World.GetOrCreateSystemManaged<SimulationSystem>();
            garbageAccessResults = new NativeQueue<PickupTargetsJob.GarbageAccess>(Allocator.Persistent);
            overdueGarbage = new NativeList<Pickup>(Allocator.Persistent);
            producers = GetEntityQuery(new EntityQueryDesc {
                All = new[] { ComponentType.ReadWrite<GarbageProducer>(), ComponentType.ReadOnly<Building>() },
                None = new[] { ComponentType.ReadOnly<Deleted>(), ComponentType.ReadOnly<Temp>() }
            });
            var components = new[] { ComponentType.ReadWrite<ServiceRequest>(), ComponentType.ReadWrite<GarbageCollectionRequest>(),
                ComponentType.ReadOnly<RequestGroup>() };
            collectionArchetype = EntityManager.CreateArchetype(components);
            collectionRequests = GetEntityQuery(new EntityQueryDesc {
                All = components,
                None = new[] { ComponentType.ReadOnly<Deleted>(), ComponentType.ReadOnly<Temp>() }
            });
            // GarbagePathfindSetup excludes direct requests that already have a handler or a search in progress.
            unassignedGarbage = GetEntityQuery(new EntityQueryDesc {
                All = new[] { ComponentType.ReadOnly<GarbageCollectionRequest>(), ComponentType.ReadOnly<ServiceRequest>() },
                None = new[] { ComponentType.ReadOnly<Dispatched>(), ComponentType.ReadOnly<PathInformation>(),
                    ComponentType.ReadOnly<Deleted>(), ComponentType.ReadOnly<Temp>() }
            }).GetEntityQueryMask();
        }

        private void ClearGarbage()
        {
            warnings.Clear();
            garbageRoutes.Clear();
            warnedBuildings.Clear();
            directRequestsByBuilding.Clear();
            indexedDirectRequests = false;
            overdueGarbage.Clear();
            scannedGarbage = false;
        }

        private void UpdateGarbageRoutes()
        {
            while (garbageAccessResults.TryDequeue(out var result))
            {
                if (!warnings.TryGetValue(result.Building, out var warned)) continue;
                if (result.Reverse)
                {
                    if (warned.ReverseAccessTargets == result.Targets) continue;
                    warned.ReverseAccessTargets = result.Targets;
                    LogGarbage(result.Building, "collector search road access candidates " + result.Targets);
                }
                else
                {
                    if (warned.AccessTargets == result.Targets) continue;
                    warned.AccessTargets = result.Targets;
                    LogGarbage(result.Building, "road access candidates " + result.Targets);
                }
            }
            uint frame = clock.frameIndex;
            if (!scannedGarbage || unchecked(frame - lastGarbageScan) >= GarbageScanInterval)
            {
                garbageRoutes.Clear();
                warnedBuildings.Clear();
                indexedDirectRequests = false;
                producers.CompleteDependency();
                var producerType = GetComponentTypeHandle<GarbageProducer>(true);
                var entityType = GetEntityTypeHandle();
                using (var chunks = producers.ToArchetypeChunkArray(Allocator.Temp))
                {
                    foreach (var chunk in chunks)
                    {
                        var data = chunk.GetNativeArray(ref producerType);
                        var buildings = chunk.GetNativeArray(entityType);
                        for (int i = 0; i < data.Length; i++)
                            if ((data[i].m_Flags & GarbageProducerFlags.GarbagePilingUpWarning) != 0)
                                warnedBuildings.Add(buildings[i]);
                    }
                }
                // Recovering a request can change archetypes. Finish reading every chunk first.
                foreach (var building in warnedBuildings)
                    ObserveGarbage(building, EntityManager.GetComponentData<GarbageProducer>(building), frame);
                expiredWarnings.Clear();
                foreach (var pair in warnings)
                {
                    if (pair.Value.LastSeen == frame) continue;
                    if (pair.Value.Assisted && TryRead(pair.Key, out GarbageProducer producer) &&
                        producer.m_Garbage < pair.Value.Peak &&
                        (producer.m_Flags & GarbageProducerFlags.GarbagePilingUpWarning) == 0)
                        LogGarbage(pair.Key, "warning cleared, amount " + pair.Value.Peak + " -> " + producer.m_Garbage);
                    expiredWarnings.Add(pair.Key);
                }
                foreach (var building in expiredWarnings) warnings.Remove(building);
                lastGarbageScan = frame;
                scannedGarbage = true;
            }
            overdueGarbage.Clear();
            foreach (var pending in garbageRoutes)
            {
                var route = pending;
                if (!IsOwnRequest(route.Request, route.Building)) continue;
                routing.TryAdd(route.Request, route);
                if (!TryRead(route.Request, out Dispatched dispatch))
                    overdueGarbage.Add(route);
                else if (EntityManager.HasComponent<GarbageTruck>(dispatch.m_Handler) &&
                    TryRead(dispatch.m_Handler, out Target target) && target.m_Target == route.Building)
                {
                    route.Vehicle = dispatch.m_Handler;
                    routing.TryAdd(route.Vehicle, route);
                }
            }
        }

        private void ObserveGarbage(Entity building, GarbageProducer producer, uint frame)
        {
            if (!warnings.TryGetValue(building, out var warning))
            {
                warning = new GarbageWarning { LastProgress = frame, Amount = producer.m_Garbage, Peak = producer.m_Garbage };
                warnings.Add(building, warning);
            }
            warning.LastSeen = frame;
            if (producer.m_Garbage < warning.Amount) warning.LastProgress = frame;
            warning.Amount = producer.m_Garbage;
            warning.Peak = System.Math.Max(warning.Peak, warning.Amount);
            var request = producer.m_CollectionRequest;
            bool valid = TryRead(request, out GarbageCollectionRequest call) && !EntityManager.HasComponent<Deleted>(request);
            bool direct = valid && call.m_Target == building;
            bool delayed = unchecked(frame - warning.LastProgress) >= GarbageWait;
            if (!direct)
            {
                bool hasOwn = IsOwnRequest(warning.Request, building);
                if (!delayed && !hasOwn) return;
                // An opportunistic reservation can cover another route for an entire collection
                // cycle. Preserve that route and give this producer a single direct, native request.
                request = hasOwn ? warning.Request : GetDirectRequest(building, producer.m_Garbage);
                call = EntityManager.GetComponentData<GarbageCollectionRequest>(request);
                producer.m_CollectionRequest = request;
                producer.m_DispatchIndex = call.m_DispatchIndex;
                EntityManager.SetComponentData(building, producer);
            }
            if (!TryRead(request, out ServiceRequest service) || (service.m_Flags & ServiceRequestFlags.Reversed) != 0) return;
            bool assigned = EntityManager.HasComponent<Dispatched>(request);
            if (!delayed && !warning.Assisted && (assigned || service.m_FailCount < MinimumFailures)) return;
            if (!warning.Assisted) LogGarbage(building, "prioritized collection, amount " + warning.Amount + ", failures " + service.m_FailCount);
            warning.Assisted = true;
            if (warning.Request != request)
            {
                warning.Request = request;
                warning.Retry = default;
            }
            if (call.m_Priority < producer.m_Garbage)
            {
                call.m_Priority = producer.m_Garbage;
                EntityManager.SetComponentData(request, call);
            }
            var route = new Pickup { Building = building, Request = request };
            if (!assigned) LimitRetry(request, building, ref service, ref warning.Retry);
            garbageRoutes.Add(route);
        }

        private bool IsOwnRequest(Entity request, Entity building)
        {
            return TryRead(request, out GarbageCollectionRequest call) && call.m_Target == building &&
                !EntityManager.HasComponent<Deleted>(request) && TryRead(request, out ServiceRequest service) &&
                (service.m_Flags & ServiceRequestFlags.Reversed) == 0;
        }

        private Entity GetDirectRequest(Entity building, int amount)
        {
            // A newly generated request may be waiting for the dispatcher's first validation.
            if (!indexedDirectRequests)
            {
                directRequestsByBuilding.Clear();
                collectionRequests.CompleteDependency();
                var calls = GetComponentTypeHandle<GarbageCollectionRequest>(true);
                var services = GetComponentTypeHandle<ServiceRequest>(true);
                var entityType = GetEntityTypeHandle();
                using (var chunks = collectionRequests.ToArchetypeChunkArray(Allocator.Temp))
                    foreach (var chunk in chunks)
                    {
                        var requests = chunk.GetNativeArray(ref calls);
                        var serviceData = chunk.GetNativeArray(ref services);
                        var entities = chunk.GetNativeArray(entityType);
                        for (int i = 0; i < requests.Length; i++)
                            if ((serviceData[i].m_Flags & ServiceRequestFlags.Reversed) == 0 &&
                                !directRequestsByBuilding.ContainsKey(requests[i].m_Target))
                                directRequestsByBuilding.Add(requests[i].m_Target, entities[i]);
                    }
                indexedDirectRequests = true;
            }
            if (directRequestsByBuilding.TryGetValue(building, out var pending)) return pending;
            var flags = default(GarbageCollectionRequestFlags);
            if (TryRead(building, out PrefabRef prefab) && TryRead(prefab.m_Prefab, out SpawnableBuildingData lot) &&
                TryRead(lot.m_ZonePrefab, out ZoneData zone) && zone.m_AreaType == Game.Zones.AreaType.Industrial)
                flags |= GarbageCollectionRequestFlags.IndustrialWaste;
            var request = EntityManager.CreateEntity(collectionArchetype);
            EntityManager.SetComponentData(request, new GarbageCollectionRequest(building, amount, flags));
            EntityManager.SetComponentData(request, new RequestGroup(32));
            directRequestsByBuilding.Add(building, request);
            return request;
        }

        private void LogGarbage(Entity building, string message)
        {
            string site = TryRead(building, out PrefabRef prefab) && prefabs.TryGetPrefab(prefab, out PrefabBase asset)
                ? asset.name : building.ToString();
            Debug.Log("[CivicServiceTraffic.Garbage] " + building + " " + site + " " + message);
        }
    }
}
