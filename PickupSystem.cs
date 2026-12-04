using System.Collections.Generic;
using Game;
using Game.Buildings;
using Game.Citizens;
using Game.Common;
using Game.Creatures;
using Game.Pathfind;
using Game.Prefabs;
using Game.SceneFlow;
using Game.Simulation;
using Temp = Game.Tools.Temp;
using SavePurpose = Colossal.Serialization.Entities.Purpose;
using Resident = Game.Creatures.Resident;
using Unity.Collections;
using Unity.Entities;
using Unity.Jobs;
using UnityEngine;
using Hearse = Game.Vehicles.Hearse;

namespace CivicServiceTraffic
{
    public sealed partial class PickupSystem : GameSystemBase
    {
        private const int MinimumFailures = 4;
        private const HealthProblemFlags Waiting = HealthProblemFlags.Dead | HealthProblemFlags.RequireTransport;
        private NativeParallelHashMap<Entity, Pickup> routing;
        private JobHandle readers;
        private EntityQuery requests;
        private PrefabSystem prefabs;
        private readonly Dictionary<Entity, Case> cases = new Dictionary<Entity, Case>();
        private readonly List<Entity> finished = new List<Entity>();
        private bool haveRoutes;

        private sealed class Case
        {
            public Pickup Pickup;
            public bool Arrived, Aboard;
            public RetryBackoff Retry;
            public string Site;
        }

        private struct RetryBackoff
        {
            public bool Observed;
            public byte Failures;
            public int NextDelay;
        }

        protected override void OnCreate()
        {
            base.OnCreate();
            prefabs = World.GetOrCreateSystemManaged<PrefabSystem>();
            requests = GetEntityQuery(new EntityQueryDesc {
                All = new[] { ComponentType.ReadOnly<HealthcareRequest>(), ComponentType.ReadWrite<ServiceRequest>() },
                None = new[] { ComponentType.ReadOnly<Deleted>(), ComponentType.ReadOnly<Temp>() }
            });
            routing = new NativeParallelHashMap<Entity, Pickup>(64, Allocator.Persistent);
            InitializeGarbage();
        }

        public override int GetUpdateInterval(SystemUpdatePhase phase) => 16;

        protected override void OnGamePreload(SavePurpose purpose, GameMode mode)
        {
            base.OnGamePreload(purpose, mode);
            readers.Complete();
            garbageAccessResults.Clear();
            routing.Clear();
            haveRoutes = false;
            cases.Clear();
            ClearGarbage();
        }

        protected override void OnDestroy()
        {
            readers.Complete();
            if (routing.IsCreated) routing.Dispose();
            if (garbageAccessResults.IsCreated) garbageAccessResults.Dispose();
            if (overdueGarbage.IsCreated) overdueGarbage.Dispose();
            base.OnDestroy();
        }

        internal JobHandle AppendTargets(PathfindSetupSystem setup, SetupTargetType type,
            PathfindSetupSystem.SetupData batch, JobHandle dependency)
        {
            if (!haveRoutes || batch.Length == 0) return dependency;
            if (type == SetupTargetType.GarbageCollectorRequest)
            {
                if (overdueGarbage.IsEmpty) return dependency;
                var reverse = new ReverseGarbageTargetsJob {
                    Batch = batch, Overdue = overdueGarbage.AsArray(), UnassignedRequests = unassignedGarbage,
                    Calls = setup.GetComponentLookup<GarbageCollectionRequest>(true),
                    Services = setup.GetComponentLookup<ServiceRequest>(true),
                    Producers = setup.GetComponentLookup<GarbageProducer>(true),
                    Facilities = setup.GetComponentLookup<Game.Buildings.GarbageFacility>(true),
                    Trucks = setup.GetComponentLookup<Game.Vehicles.GarbageTruck>(true),
                    Districts = setup.GetComponentLookup<Game.Areas.CurrentDistrict>(true),
                    ServiceDistricts = setup.GetBufferLookup<Game.Areas.ServiceDistrict>(true),
                    GarbageAccessResults = garbageAccessResults.AsParallelWriter()
                };
                readers = reverse.Schedule(batch.Length, 32, JobHandle.CombineDependencies(readers, dependency));
                return readers;
            }
            var job = new PickupTargetsJob { Batch = batch, Pickups = routing, GarbageAccessResults = garbageAccessResults.AsParallelWriter() };
            var handle = job.Schedule(batch.Length, 64, JobHandle.CombineDependencies(readers, dependency));
            readers = handle;
            return handle;
        }

        protected override void OnUpdate()
        {
            if (!GameManager.instance.gameMode.IsGame()) return;
            readers.Complete();
            readers = default;
            routing.Clear();
            requests.CompleteDependency();
            var calls = GetComponentTypeHandle<HealthcareRequest>(true);
            var services = GetComponentTypeHandle<ServiceRequest>(true);
            var entityType = GetEntityTypeHandle();
            using (var chunks = requests.ToArchetypeChunkArray(Allocator.Temp))
                foreach (var chunk in chunks)
                {
                    var entities = chunk.GetNativeArray(entityType);
                    var callData = chunk.GetNativeArray(ref calls);
                    var serviceData = chunk.GetNativeArray(ref services);
                    for (int i = 0; i < entities.Length; i++)
                        if (callData[i].m_Type == HealthcareRequestType.Hearse)
                            ObserveRequest(entities[i], callData[i], serviceData[i]);
                }
            finished.Clear();
            foreach (var entry in cases)
                if (ObserveTransport(entry.Value)) finished.Add(entry.Key);
            foreach (var citizen in finished) cases.Remove(citizen);
            UpdateGarbageRoutes();
            haveRoutes = !routing.IsEmpty;
        }

        private void ObserveRequest(Entity request, HealthcareRequest call, ServiceRequest service)
        {
            if ((service.m_Flags & ServiceRequestFlags.Reversed) != 0) return;
            if (!cases.TryGetValue(call.m_Citizen, out var tracked) && service.m_FailCount < MinimumFailures) return;
            if (!TryRead(call.m_Citizen, out HealthProblem health) || (health.m_Flags & Waiting) != Waiting ||
                health.m_HealthcareRequest != request) return;
            bool assigned = TryRead(request, out Dispatched dispatch);
            var vehicle = assigned && TryRead(dispatch.m_Handler, out Hearse responding) &&
                responding.m_TargetCorpse == call.m_Citizen ? dispatch.m_Handler : Entity.Null;
            bool atBuilding = TryRead(call.m_Citizen, out CurrentBuilding location) && location.m_CurrentBuilding != Entity.Null;
            var building = location.m_CurrentBuilding;
            var resident = Entity.Null;
            if (!atBuilding)
            {
                resident = GetBoardingResident(call.m_Citizen, vehicle, out building);
                if (resident == Entity.Null) return;
            }
            if (tracked == null)
            {
                if (assigned && vehicle == Entity.Null) return;
                var anchor = building;
                for (int depth = 0; depth < 8 && !EntityManager.HasComponent<Building>(anchor); depth++)
                {
                    if (!EntityManager.HasComponent<Game.Buildings.ServiceUpgrade>(anchor) ||
                        !TryRead(anchor, out Owner owner) || owner.m_Owner == anchor) return;
                    anchor = owner.m_Owner;
                }
                if (!EntityManager.HasComponent<Building>(anchor)) return;
                tracked = new Case {
                    Pickup = new Pickup { Citizen = call.m_Citizen, Request = request, Building = building, Anchor = anchor },
                    Site = TryRead(building, out PrefabRef prefab) && prefabs.TryGetPrefab(prefab, out PrefabBase asset)
                        ? asset.name : building.ToString()
                };
                cases.Add(call.m_Citizen, tracked);
                Log(tracked, "eligible after " + service.m_FailCount + " failures");
            }
            if (tracked.Pickup.Request != request || tracked.Pickup.Building != building) return;
            var pickup = tracked.Pickup;
            if (!assigned)
            {
                LimitRetry(request, call.m_Citizen, ref service, ref tracked.Retry);
                routing.TryAdd(request, pickup);
                return;
            }
            if (vehicle == Entity.Null) return;
            bool newlyDispatched = pickup.Vehicle != vehicle;
            pickup.Vehicle = vehicle;
            pickup.BoardingResident = resident;
            tracked.Pickup = pickup;
            if (newlyDispatched) Log(tracked, "dispatched " + vehicle);
            if (atBuilding)
            {
                routing.TryAdd(vehicle, pickup);
                routing.TryAdd(pickup.Citizen, pickup);
            }
            else routing.TryAdd(resident, pickup);
        }

        private Entity GetBoardingResident(Entity citizen, Entity vehicle, out Entity building)
        {
            building = Entity.Null;
            if (vehicle == Entity.Null || !TryRead(citizen, out CurrentTransport transport)) return Entity.Null;
            var resident = transport.m_CurrentTransport;
            if (!TryRead(resident, out Resident human) || human.m_Citizen != citizen ||
                !TryRead(resident, out Target target) || target.m_Target != vehicle ||
                !TryRead(resident, out Game.Objects.TripSource trip) || trip.m_Source == Entity.Null ||
                EntityManager.HasComponent<CurrentVehicle>(resident)) return Entity.Null;
            building = trip.m_Source;
            return resident;
        }

        private void LimitRetry(Entity request, Entity key, ref ServiceRequest service, ref RetryBackoff backoff)
        {
            if (EntityManager.HasComponent<PathInformation>(request)) return;
            int delay = backoff.NextDelay + (key.Index & 7);
            if (backoff.Observed && backoff.Failures == service.m_FailCount &&
                (service.m_FailCount != byte.MaxValue || service.m_Cooldown <= delay)) return;
            // The failure counter saturates at 255. A fresh native cooldown still identifies the next failed attempt.
            backoff.Observed = true;
            backoff.Failures = service.m_FailCount;
            backoff.NextDelay = backoff.NextDelay == 0 ? 8 : System.Math.Min(backoff.NextDelay * 2, 64);
            if (service.m_Cooldown <= delay) return;
            service.m_Cooldown = (byte)delay;
            EntityManager.SetComponentData(request, service);
        }

        private bool ObserveTransport(Case tracked)
        {
            var pickup = tracked.Pickup;
            if (!EntityManager.Exists(pickup.Citizen)) return true;
            if (TryRead(pickup.Citizen, out CurrentBuilding location) &&
                EntityManager.HasComponent<Game.Buildings.DeathcareFacility>(location.m_CurrentBuilding))
            {
                Log(tracked, "admitted to " + location.m_CurrentBuilding);
                return true;
            }
            if (!tracked.Arrived && TryRead(pickup.Vehicle, out Hearse hearse) && hearse.m_TargetCorpse == pickup.Citizen &&
                (hearse.m_State & Game.Vehicles.HearseFlags.AtTarget) != 0)
            {
                tracked.Arrived = true;
                Log(tracked, "hearse at pickup");
            }
            if (TryRead(pickup.Citizen, out CurrentTransport transport) &&
                TryRead(transport.m_CurrentTransport, out CurrentVehicle seat) && TryRead(seat.m_Vehicle, out Hearse _) &&
                (seat.m_Flags & CreatureVehicleFlags.Ready) != 0)
            {
                if (!tracked.Aboard)
                {
                    tracked.Aboard = true;
                    tracked.Pickup.Vehicle = seat.m_Vehicle;
                    Log(tracked, "on board " + seat.m_Vehicle);
                }
                return false;
            }
            if (tracked.Aboard && TryRead(pickup.Citizen, out TravelPurpose trip) &&
                trip.m_Purpose == Game.Citizens.Purpose.Deathcare) return false;
            return !TryRead(pickup.Citizen, out HealthProblem health) ||
                   health.m_HealthcareRequest != pickup.Request || !EntityManager.Exists(pickup.Request);
        }

        private bool TryRead<T>(Entity entity, out T data) where T : unmanaged, IComponentData
        {
            if (EntityManager.HasComponent<T>(entity))
            {
                data = EntityManager.GetComponentData<T>(entity);
                return true;
            }
            data = default;
            return false;
        }

        private static void Log(Case tracked, string action)
        {
            Debug.Log("[CivicServiceTraffic] " + tracked.Pickup.Citizen + " " + tracked.Site + " " + action);
        }
    }
}
