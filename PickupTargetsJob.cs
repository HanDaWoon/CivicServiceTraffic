using Colossal.Mathematics;
using Game.Areas;
using Game.Buildings;
using Game.Net;
using Game.Pathfind;
using Game.Simulation;
using Unity.Collections;
using Unity.Entities;
using Unity.Jobs;
using Unity.Mathematics;

namespace CivicServiceTraffic
{
    internal struct Pickup
    {
        public Entity Citizen, Building, Anchor, Request, Vehicle, BoardingResident;

        // The native dispatcher targets the citizen. The vehicle targets the building.
        // The boarding trip starts from the building and is issued only after dispatch.
        internal bool Matches(Entity owner, Entity target, bool start)
        {
            if (Citizen == Entity.Null) return !start && target == Building && (owner == Request || owner == Vehicle);
            if (owner == Request) return !start && target == Citizen;
            if (Vehicle == Entity.Null) return false;
            if (owner == Vehicle) return !start && target == Building;
            if (owner == BoardingResident && BoardingResident != Entity.Null)
                return start && (target == owner || target == Building);
            return owner == Citizen && start && (target == Building || target == Citizen);
        }
    }

    internal struct PickupTargetsJob : IJobParallelFor
    {
        internal struct GarbageAccess
        {
            internal Entity Building;
            internal int Targets;
            internal bool Reverse;
        }

        [ReadOnly] public NativeParallelHashMap<Entity, Pickup> Pickups;
        public NativeQueue<GarbageAccess>.ParallelWriter GarbageAccessResults;
        public PathfindSetupSystem.SetupData Batch;

        public void Execute(int index)
        {
            Batch.GetItem(index, out var target, out var owner, out var seeker);
            if (!Pickups.TryGetValue(owner, out var pickup) || !pickup.Matches(owner, target, seeker.m_IsStartTarget))
                return;
            var flags = EdgeFlags.DefaultMask;
            if ((seeker.m_SetupQueueTarget.m_Flags & SetupTargetFlags.SecondaryPath) != 0) flags |= EdgeFlags.Secondary;
            var random = seeker.m_RandomSeed.GetRandom(target.Index);
            if (pickup.Citizen == Entity.Null)
            {
                int added = AddGarbageRoadTargets(ref seeker, ref random, pickup.Building, target, 100f, flags);
                GarbageAccessResults.Enqueue(new GarbageAccess { Building = pickup.Building, Targets = added });
                return;
            }
            if (owner == pickup.BoardingResident)
            {
                if (!seeker.m_CurrentTransport.TryGetComponent(pickup.Citizen, out var transport) ||
                    transport.m_CurrentTransport != owner) return;
            }
            else if (!seeker.m_CurrentBuilding.TryGetComponent(pickup.Citizen, out var location) ||
                     location.m_CurrentBuilding != pickup.Building) return;
            var building = pickup.Anchor;
            for (int depth = 0; depth < 8 && seeker.m_Building.TryGetComponent(building, out var data); depth++)
            {
                // The result always belongs to the original target, including at an upgrade's main entrance.
                // The engine retains control of district eligibility, dispatch, loading and facility admission.
                if (building != pickup.Building) seeker.FindTargets(target, building, 100f, flags, true, false);
                if (data.m_RoadEdge != Entity.Null && seeker.m_SubLane.TryGetBuffer(data.m_RoadEdge, out var lanes) &&
                    seeker.m_Transform.TryGetComponent(building, out var transform) &&
                    seeker.m_PrefabRef.TryGetComponent(building, out var prefab) &&
                    seeker.m_BuildingData.TryGetComponent(prefab.m_Prefab, out var lot))
                {
                    var front = BuildingUtils.CalculateFrontPosition(transform, lot.m_LotSize.y);
                    AddFrontage(ref seeker, ref random, target, data.m_RoadEdge, lanes, front, flags);
                }
                if (!seeker.m_Owner.TryGetComponent(building, out var parent) || parent.m_Owner == building) break;
                building = parent.m_Owner;
            }
        }

        // The reverse dispatcher's destination is the request entity. Its access road belongs to the building.
        internal static int AddGarbageRoadTargets(ref PathfindTargetSeeker<PathfindSetupBuffer> seeker, ref Random random,
            Entity building, Entity result, float cost, EdgeFlags flags)
        {
            if (!seeker.m_Building.TryGetComponent(building, out var lot) ||
                !seeker.m_Curve.TryGetComponent(lot.m_RoadEdge, out var road) ||
                !seeker.m_Transform.TryGetComponent(building, out var transform) ||
                !seeker.m_SubLane.TryGetBuffer(lot.m_RoadEdge, out var roadLanes)) return 0;
            var point = MathUtils.Position(road.m_Bezier, math.saturate(lot.m_CurvePosition));
            if (math.abs(point.y - transform.m_Position.y) > 8f) return 0;
            int added = seeker.AddEdgeTargets(ref random, result, cost, flags, lot.m_RoadEdge, point, 24f, false, false);
            for (int i = 0; i < roadLanes.Length; i++)
            {
                var lane = roadLanes[i].m_SubLane;
                if (!seeker.m_CarLane.TryGetComponent(lane, out var car) || car.m_AccessRestriction != Entity.Null ||
                    (car.m_Flags & (CarLaneFlags.Forbidden | CarLaneFlags.SideConnection | CarLaneFlags.Runway)) != 0 ||
                    !seeker.m_Curve.TryGetComponent(lane, out var curve) || curve.m_Length < 1f) continue;
                if (MathUtils.Distance(curve.m_Bezier, point, out float t) > 24f) continue;
                var approach = MathUtils.Position(curve.m_Bezier, t);
                if (math.abs(approach.y - transform.m_Position.y) <= 8f)
                    added += seeker.AddEdgeTargets(ref random, result, cost + 2f, flags, lot.m_RoadEdge, approach, 2f, false, false);
            }
            return added;
        }

        private static void AddFrontage(ref PathfindTargetSeeker<PathfindSetupBuffer> seeker, ref Random random,
            Entity target, Entity edge, DynamicBuffer<SubLane> lanes, float3 front, EdgeFlags flags)
        {
            // Pick the public sidewalk on the building's *own* road at the entrance elevation.
            // Nearby parallel roads, overpasses and the far side of a divided street are not candidates.
            Entity sidewalk = Entity.Null;
            float parameter = 0f, length = 0f, nearest = 16f;
            for (int i = 0; i < lanes.Length; i++)
            {
                var lane = lanes[i].m_SubLane;
                if (!seeker.m_PedestrianLane.TryGetComponent(lane, out var pedestrian) ||
                    pedestrian.m_AccessRestriction != Entity.Null ||
                    (pedestrian.m_Flags & (PedestrianLaneFlags.Crosswalk | PedestrianLaneFlags.OnWater |
                                           PedestrianLaneFlags.SideConnection)) != 0 ||
                    !seeker.m_Curve.TryGetComponent(lane, out var curve) || curve.m_Length < 1f) continue;
                var distance = MathUtils.Distance(curve.m_Bezier, front, out float t);
                if (distance >= nearest || math.abs(MathUtils.Position(curve.m_Bezier, t).y - front.y) > 4f) continue;
                nearest = distance;
                sidewalk = lane;
                parameter = t;
                length = curve.m_Length;
            }
            if (sidewalk == Entity.Null) return;

            // Let the game select vehicle access on this frontage. Additional pedestrian destinations
            // let the same multimodal search find a legal boarding connection along the continuous sidewalk.
            seeker.AddEdgeTargets(ref random, target, 120f, flags, edge, front, 16f, false, false);
            if ((seeker.m_SetupQueueTarget.m_Methods & PathMethod.Pedestrian) == 0) return;
            seeker.AddTarget(ref random, target, sidewalk, parameter, 120f + nearest, flags);
            float delta = math.min(0.25f, 16f / length);
            if (parameter > delta) seeker.AddTarget(ref random, target, sidewalk, parameter - delta, 140f + nearest, flags);
            if (parameter < 1f - delta) seeker.AddTarget(ref random, target, sidewalk, parameter + delta, 140f + nearest, flags);
        }
    }

    internal struct ReverseGarbageTargetsJob : IJobParallelFor
    {
        [ReadOnly] public NativeArray<Pickup> Overdue;
        public EntityQueryMask UnassignedRequests;
        [ReadOnly] public ComponentLookup<ServiceRequest> Services;
        [ReadOnly] public ComponentLookup<GarbageCollectionRequest> Calls;
        [ReadOnly] public ComponentLookup<GarbageProducer> Producers;
        [ReadOnly] public ComponentLookup<GarbageFacility> Facilities;
        [ReadOnly] public ComponentLookup<Game.Vehicles.GarbageTruck> Trucks;
        [ReadOnly] public ComponentLookup<CurrentDistrict> Districts;
        [ReadOnly] public BufferLookup<ServiceDistrict> ServiceDistricts;
        public NativeQueue<PickupTargetsJob.GarbageAccess>.ParallelWriter GarbageAccessResults;
        public PathfindSetupSystem.SetupData Batch;

        public void Execute(int index)
        {
            Batch.GetItem(index, out _, out var owner, out var seeker);
            if (seeker.m_IsStartTarget || !Services.TryGetComponent(owner, out var service) ||
                (service.m_Flags & ServiceRequestFlags.Reversed) == 0 || !Calls.TryGetComponent(owner, out var search)) return;
            var provider = search.m_Target;
            if (Trucks.TryGetComponent(provider, out var truck))
            {
                if (truck.m_TargetRequest != owner || truck.m_RequestCount > 1 || seeker.m_ParkedCar.HasComponent(provider) ||
                    (truck.m_State & (Game.Vehicles.GarbageTruckFlags.Disabled | Game.Vehicles.GarbageTruckFlags.EstimatedFull)) != 0) return;
                provider = seeker.m_Owner.TryGetComponent(provider, out var vehicleOwner) ? vehicleOwner.m_Owner : Entity.Null;
            }
            else
            {
                const GarbageFacilityFlags ready = GarbageFacilityFlags.HasAvailableGarbageTrucks | GarbageFacilityFlags.HasAvailableSpace;
                if (!Facilities.TryGetComponent(provider, out var facility) || facility.m_TargetRequest != owner ||
                    (facility.m_Flags & ready) != ready || !seeker.m_PrefabRef.HasComponent(provider)) return;
            }
            var random = seeker.m_RandomSeed.GetRandom(index);
            bool industrialOnly = (search.m_Flags & GarbageCollectionRequestFlags.IndustrialWaste) != 0;
            for (int i = 0; i < Overdue.Length; i++)
            {
                var candidate = Overdue[i];
                if (!Calls.TryGetComponent(candidate.Request, out var call) || call.m_Target != candidate.Building ||
                    !UnassignedRequests.MatchesIgnoreFilter(candidate.Request) ||
                    !Services.TryGetComponent(candidate.Request, out var direct) || (direct.m_Flags & ServiceRequestFlags.Reversed) != 0 ||
                    !Producers.TryGetComponent(candidate.Building, out var producer) || producer.m_CollectionRequest != candidate.Request ||
                    (producer.m_Flags & GarbageProducerFlags.GarbagePilingUpWarning) == 0) continue;
                bool industrial = (call.m_Flags & GarbageCollectionRequestFlags.IndustrialWaste) != 0;
                if (industrialOnly && !industrial) continue;
                var district = Districts.TryGetComponent(candidate.Building, out var location) ? location.m_District : Entity.Null;
                if (!AreaUtils.CheckServiceDistrict(district, provider, ServiceDistricts)) continue;
                float cost = random.NextFloat(30f) + (!industrialOnly && industrial ? 30f : 0f);
                int added = PickupTargetsJob.AddGarbageRoadTargets(ref seeker, ref random, candidate.Building,
                    candidate.Request, cost, EdgeFlags.DefaultMask);
                GarbageAccessResults.Enqueue(new PickupTargetsJob.GarbageAccess { Building = candidate.Building, Targets = added, Reverse = true });
            }
        }
    }
}
