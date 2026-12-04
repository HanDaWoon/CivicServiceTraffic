using System;
using System.Collections.Generic;
using System.Globalization;
using Colossal.UI.Binding;
using Game;
using Game.Buildings;
using Game.Common;
using Game.Pathfind;
using Game.Simulation;
using Game.UI;
using Game.UI.InGame;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using Transform = Game.Objects.Transform;
using MailBox = Game.Routes.MailBox;
using OwnedVehicle = Game.Vehicles.OwnedVehicle;
using Vehicle = Game.Vehicles.Vehicle;

namespace CivicServiceTraffic
{
    public sealed partial class RequestStatusSection : InfoSectionBase
    {
        protected override string group => "CivicServiceTraffic";
        protected override void Reset() { }
        protected override void OnProcess() { }
        public override void OnWriteProperties(IJsonWriter writer) { }
        protected override void OnUpdate()
        {
            visible = EntityManager.HasComponent<Building>(selectedEntity) ||
                EntityManager.HasComponent<MailBox>(selectedEntity);
        }
    }

    public sealed partial class RequestStatusUISystem : UISystemBase
    {
        private const string Group = "CivicServiceTraffic";
        private RawValueBinding status;
        private SelectedInfoUISystem selection;
        private NameSystem names;
        private SimulationSystem simulation;
        private TimeSystem time;
        private RequestHistorySystem history;
        private CollectionPrioritySystem priorities;
        private PickupSystem pickups;
        private EntityQuery healthcare, timeData;
        private Entity lastSite;
        private float nextRefresh;
        private readonly List<Row> rows = new List<Row>();
        private readonly List<Row> routeReservations = new List<Row>();
        private readonly HashSet<Entity> shown = new HashSet<Entity>();
        private readonly HashSet<Entity> sites = new HashSet<Entity>();
        private readonly Dictionary<uint, string> clockLabels = new Dictionary<uint, string>();
        public override GameMode gameMode => GameMode.Game;

        private struct Row
        {
            public string Kind, State;
            public Entity Site, Request, Person, Facility, Vehicle;
            public PostVanRequestFlags Mail;
            public bool Shared;
            public Entity RouteTarget;
        }

        protected override void OnCreate()
        {
            base.OnCreate();
            selection = World.GetOrCreateSystemManaged<SelectedInfoUISystem>();
            selection.AddTopSection(World.GetOrCreateSystemManaged<RequestStatusSection>());
            simulation = World.GetOrCreateSystemManaged<SimulationSystem>();
            time = World.GetOrCreateSystemManaged<TimeSystem>();
            names = World.GetOrCreateSystemManaged<NameSystem>();
            history = World.GetOrCreateSystemManaged<RequestHistorySystem>();
            priorities = World.GetOrCreateSystemManaged<CollectionPrioritySystem>();
            pickups = World.GetOrCreateSystemManaged<PickupSystem>();
            timeData = GetEntityQuery(ComponentType.ReadOnly<TimeData>());
            healthcare = GetEntityQuery(new EntityQueryDesc {
                All = new[] { ComponentType.ReadOnly<HealthcareRequest>(), ComponentType.ReadOnly<ServiceRequest>() },
                None = new[] { ComponentType.ReadOnly<Deleted>(), ComponentType.ReadOnly<Game.Tools.Temp>() }
            });
            AddBinding(status = new RawValueBinding(Group, "requests", WriteStatus));
            AddBinding(new TriggerBinding<int, int>(Group, "follow", FollowVehicle));
        }

        protected override void OnUpdate()
        {
            base.OnUpdate();
            if (!status.active) return;
            var site = selection.selectedEntity;
            float now = UnityEngine.Time.unscaledTime;
            if (site == lastSite && now < nextRefresh) return;
            nextRefresh = now + 1f;
            lastSite = site;
            status.Update();
        }

        private bool Read<T>(Entity e, out T value) where T : unmanaged, IComponentData
        {
            if (EntityManager.HasComponent<T>(e))
            {
                value = EntityManager.GetComponentData<T>(e);
                return true;
            }
            value = default;
            return false;
        }

        private void Collect(Entity site)
        {
            rows.Clear();
            routeReservations.Clear();
            shown.Clear();
            sites.Clear();
            if (!EntityManager.HasComponent<Building>(site) && !EntityManager.HasComponent<MailBox>(site)) return;
            sites.Add(site);
            if (EntityManager.HasBuffer<InstalledUpgrade>(site))
            {
                var upgrades = EntityManager.GetBuffer<InstalledUpgrade>(site, true);
                for (int i = 0; i < upgrades.Length; i++)
                    if (EntityManager.Exists(upgrades[i].m_Upgrade)) sites.Add(upgrades[i].m_Upgrade);
            }
            CollectDirect(site);
            foreach (var part in sites)
                if (part != site) CollectDirect(part);
            // A request may reserve the main building and several upgrades. Prefer its actual
            // destination whenever it is in the selection, and emit the request entity once.
            foreach (var reservation in routeReservations) Add(reservation);
            if (EntityManager.HasComponent<Building>(site)) CollectMedical();
            pickups.AddTransportStatus(sites, AddTransport);
            rows.Sort((a, b) => {
                int c = string.CompareOrdinal(a.Kind, b.Kind);
                return c == 0 ? a.Request.Index.CompareTo(b.Request.Index) : c;
            });
        }

        private void CollectDirect(Entity site)
        {
            if (Read(site, out GarbageProducer waste))
            {
                if (Read(waste.m_CollectionRequest, out GarbageCollectionRequest call) &&
                    RetainsReservation(site, call.m_Target, waste.m_DispatchIndex, call.m_DispatchIndex))
                    AddReservation(new Row { Kind = "garbage", Site = site, Request = waste.m_CollectionRequest }, call.m_Target);
                else if ((waste.m_Flags & GarbageProducerFlags.GarbagePilingUpWarning) != 0)
                    rows.Add(new Row { Kind = "garbage", Site = site, State = "warning" });
            }
            if (Read(site, out MailProducer mail) && Read(mail.m_MailRequest, out PostVanRequest post) &&
                RetainsReservation(site, post.m_Target, mail.m_DispatchIndex, post.m_DispatchIndex))
                AddReservation(new Row { Kind = "mail", Site = site, Request = mail.m_MailRequest, Mail = post.m_Flags }, post.m_Target);
            if (Read(site, out MailBox box) && Read(box.m_CollectRequest, out PostVanRequest collection) && collection.m_Target == site)
                Add(new Row { Kind = "mailbox", Site = site, Request = box.m_CollectRequest, Mail = collection.m_Flags });
            if (Read(site, out Game.Events.OnFire fire) && Read(fire.m_RescueRequest, out FireRescueRequest _))
                Add(new Row { Kind = "fire", Site = site, Request = fire.m_RescueRequest });
            if (Read(site, out Game.Events.AccidentSite incident) && Read(incident.m_PoliceRequest, out PoliceEmergencyRequest _))
                Add(new Row { Kind = "police", Site = site, Request = incident.m_PoliceRequest });
            if (Read(site, out CrimeProducer crime) && Read(crime.m_PatrolRequest, out PolicePatrolRequest patrol) && patrol.m_Target == site)
                Add(new Row { Kind = "patrol", Site = site, Request = crime.m_PatrolRequest });
        }

        private static bool RetainsReservation(Entity site, Entity target, byte producerIndex, byte requestIndex) =>
            target == site || producerIndex == requestIndex;

        private void AddReservation(Row row, Entity target)
        {
            if (target == row.Site) { Add(row); return; }
            row.Shared = true;
            row.RouteTarget = target;
            routeReservations.Add(row);
        }

        private void CollectMedical()
        {
            healthcare.CompleteDependency();
            EntityManager.CompleteDependencyBeforeRO<Game.Citizens.CurrentBuilding>();
            var at = GetComponentLookup<Game.Citizens.CurrentBuilding>(true);
            var calls = GetComponentTypeHandle<HealthcareRequest>(true);
            var flags = GetComponentTypeHandle<ServiceRequest>(true);
            var ids = GetEntityTypeHandle();
            using (var chunks = healthcare.ToArchetypeChunkArray(Allocator.Temp))
            {
                foreach (var chunk in chunks)
                {
                    var requests = chunk.GetNativeArray(ids);
                    var data = chunk.GetNativeArray(ref calls);
                    var service = chunk.GetNativeArray(ref flags);
                    for (int i = 0; i < data.Length; i++)
                    {
                        var call = data[i];
                        if ((service[i].m_Flags & ServiceRequestFlags.Reversed) != 0 ||
                            !at.TryGetComponent(call.m_Citizen, out var place) || !sites.Contains(place.m_CurrentBuilding)) continue;
                        if (!Read(call.m_Citizen, out Game.Citizens.HealthProblem health) ||
                            health.m_HealthcareRequest != requests[i]) continue;
                        Add(new Row { Site = place.m_CurrentBuilding, Request = requests[i], Person = call.m_Citizen,
                            Kind = call.m_Type == HealthcareRequestType.Hearse ? "hearse" : "ambulance" });
                    }
                }
            }
        }

        private void AddTransport(Entity site, Entity request, Entity person, Entity vehicle, string state)
        {
            if (!IsVehicle(vehicle)) return;
            for (int i = 0; i < rows.Count; i++)
            {
                var row = rows[i];
                if (row.Request != request) continue;
                row.State = state;
                row.Vehicle = vehicle;
                if (Read(vehicle, out Owner owner) && EntityManager.HasComponent<Building>(owner.m_Owner))
                    row.Facility = owner.m_Owner;
                rows[i] = row;
                return;
            }
            rows.Add(new Row { Kind = "hearse", Site = site, Request = request, Person = person, Vehicle = vehicle, State = state });
        }

        private void Add(Row row)
        {
            if (!Read(row.Request, out ServiceRequest request) || EntityManager.HasComponent<Deleted>(row.Request)) return;
            bool reverse = (request.m_Flags & ServiceRequestFlags.Reversed) != 0;
            if ((reverse && !row.Shared) || !shown.Add(row.Request)) return;
            row.State = row.Shared ? "route" : request.m_Cooldown > 0 ? "cooldown" : "waiting";
            if (Read(row.Request, out PathInformation path) && (path.m_State & PathFlags.Failed) != 0)
                row.State = "failed";
            // For a reverse search the handler can be the customer, not the source of the vehicle.
            if (!reverse && Read(row.Request, out Dispatched dispatched))
            {
                var handler = dispatched.m_Handler;
                if (IsVehicle(handler) && (!row.Shared || AssignedToRequest(handler, row.Request, row.Kind)))
                    row.Vehicle = handler;
                else if (row.Shared && IsVehicle(handler)) row.State = "routeUnconfirmed";
                else if (EntityManager.HasComponent<Building>(handler) && !EntityManager.HasComponent<Deleted>(handler))
                {
                    row.Facility = handler;
                    row.State = "facility";
                    if (EntityManager.HasBuffer<OwnedVehicle>(handler))
                    {
                        var owned = EntityManager.GetBuffer<OwnedVehicle>(handler, true);
                        for (int i = 0; i < owned.Length; i++)
                        {
                            var vehicle = owned[i].m_Vehicle;
                            if (!IsVehicle(vehicle) || !AssignedToRequest(vehicle, row.Request, row.Kind)) continue;
                            row.Vehicle = vehicle;
                            row.State = "vehicle";
                            break;
                        }
                    }
                }
            }
            if (row.Shared && row.Vehicle == Entity.Null && IsVehicle(row.RouteTarget) &&
                AssignedToRequest(row.RouteTarget, row.Request, row.Kind)) row.Vehicle = row.RouteTarget;
            if (row.Vehicle != Entity.Null)
            {
                int position = row.Shared ? QueuePosition(row.Vehicle, row.Request) : -1;
                row.State = position == 0 ? "routeFirst" : position > 0 ? "routeScheduled" : "vehicle";
                if (row.Facility == Entity.Null && Read(row.Vehicle, out Owner owner) && EntityManager.HasComponent<Building>(owner.m_Owner))
                    row.Facility = owner.m_Owner;
                if (Read(row.Vehicle, out Game.Vehicles.Hearse hearse) && (hearse.m_State & Game.Vehicles.HearseFlags.AtTarget) != 0 && hearse.m_TargetCorpse == row.Person)
                    row.State = "arrived";
                if (Read(row.Vehicle, out Game.Vehicles.Ambulance ambulance) && (ambulance.m_State & Game.Vehicles.AmbulanceFlags.AtTarget) != 0 && ambulance.m_TargetPatient == row.Person)
                    row.State = "arrived";
            }
            rows.Add(row);
        }

        private bool IsVehicle(Entity e) => EntityManager.HasComponent<Vehicle>(e) &&
            !EntityManager.HasComponent<Deleted>(e) && EntityManager.HasComponent<Transform>(e);

        private bool AssignedToRequest(Entity vehicle, Entity request, string kind)
        {
            switch (kind)
            {
                case "hearse": return Read(vehicle, out Game.Vehicles.Hearse hearse) && hearse.m_TargetRequest == request;
                case "ambulance": return Read(vehicle, out Game.Vehicles.Ambulance medic) && medic.m_TargetRequest == request;
                case "garbage": return Read(vehicle, out Game.Vehicles.GarbageTruck truck) &&
                    (truck.m_TargetRequest == request || QueuePosition(vehicle, request) >= 0);
                case "mail": case "mailbox": return Read(vehicle, out Game.Vehicles.PostVan van) &&
                    (van.m_TargetRequest == request || QueuePosition(vehicle, request) >= 0);
                case "fire": return Read(vehicle, out Game.Vehicles.FireEngine fire) && fire.m_TargetRequest == request;
                default: return Read(vehicle, out Game.Vehicles.PoliceCar police) && police.m_TargetRequest == request;
            }
        }

        private int QueuePosition(Entity vehicle, Entity request)
        {
            // Both vehicle AIs take their next forward mission from their own ServiceDispatch buffer.
            if (!EntityManager.HasBuffer<ServiceDispatch>(vehicle)) return -1;
            var queue = EntityManager.GetBuffer<ServiceDispatch>(vehicle, true);
            for (int i = 0; i < queue.Length; i++)
                if (queue[i].m_Request == request) return i;
            return -1;
        }

        private void FollowVehicle(int index, int version)
        {
            // Recheck the selected building and its live assignment after the button was drawn.
            Collect(selection.selectedEntity);
            var vehicle = new Entity { Index = index, Version = version };
            foreach (var row in rows)
                if (row.Vehicle == vehicle && IsVehicle(vehicle)) { selection.Focus(vehicle); return; }
        }

        private void WriteStatus(IJsonWriter w)
        {
            Entity site = selection.selectedEntity;
            Collect(site);
            clockLabels.Clear();
            w.TypeBegin("CivicServiceTraffic.RequestStatus");
            w.PropertyName("site"); w.Write(site.Index);
            w.PropertyName("version"); w.Write(site.Version);
            w.PropertyName("rows"); w.ArrayBegin((uint)rows.Count);
            foreach (var row in rows) WriteRow(w, row);
            w.ArrayEnd(); w.TypeEnd();
        }

        private void WriteRow(IJsonWriter w, Row row)
        {
            w.TypeBegin("CivicServiceTraffic.ServiceRequestRow");
            w.PropertyName("kind"); w.Write(row.Kind);
            w.PropertyName("state"); w.Write(row.State);
            w.PropertyName("shared"); w.Write(row.Shared);
            w.PropertyName("id"); w.Write(row.Request.Index);
            w.PropertyName("person"); WriteName(w, row.Person);
            w.PropertyName("facility"); WriteName(w, row.Facility);
            bool tracked = history.TryGet(row.Request, out var observation);
            w.PropertyName("since"); WriteTime(w, tracked ? observation.FirstSeen : (uint?)null);
            w.PropertyName("dispatchFailure"); WriteTime(w, tracked && observation.HasTimedFailure ? observation.LastFailure : (uint?)null);
            w.PropertyName("pathFailure"); WriteTime(w, tracked && observation.HasPathFailure ? observation.LastPathFailure : (uint?)null);
            w.PropertyName("failedNow"); w.Write(Read(row.Request, out PathInformation path) && (path.m_State & PathFlags.Failed) != 0);
            w.PropertyName("failures"); if (Read(row.Request, out ServiceRequest service)) w.Write((int)service.m_FailCount); else w.WriteNull();
            w.PropertyName("mailCollect"); WriteMailTime(w, row, row.Kind == "mailbox" ? PostVanRequestFlags.MailBoxTarget : PostVanRequestFlags.Collect);
            w.PropertyName("mailDeliver"); WriteMailTime(w, row, PostVanRequestFlags.Deliver);
            w.PropertyName("vehicle");
            if (row.Vehicle != Entity.Null && Read(row.Vehicle, out Transform location))
            {
                w.TypeBegin("CivicServiceTraffic.ResponseVehicle");
                w.PropertyName("index"); w.Write(row.Vehicle.Index);
                w.PropertyName("version"); w.Write(row.Vehicle.Version);
                w.PropertyName("name"); WriteName(w, row.Vehicle);
                w.PropertyName("x"); w.Write((int)math.round(location.m_Position.x));
                w.PropertyName("z"); w.Write((int)math.round(location.m_Position.z));
                w.PropertyName("distance");
                if (Read(row.Site, out Transform building))
                    w.Write((int)math.round(math.distance(location.m_Position.xz, building.m_Position.xz)));
                else w.WriteNull();
                w.TypeEnd();
            }
            else w.WriteNull();
            w.TypeEnd();
        }

        private void WriteMailTime(IJsonWriter w, Row row, PostVanRequestFlags direction)
        {
            if ((row.Mail & direction) != 0 && priorities.TryGetMailWait(row.Site, direction, out uint since)) WriteTime(w, since);
            else w.WriteNull();
        }

        private void WriteName(IJsonWriter w, Entity e)
        {
            if (e != Entity.Null && EntityManager.Exists(e)) names.BindName(w, e); else w.WriteNull();
        }

        private void WriteTime(IJsonWriter w, uint? frame)
        {
            if (!frame.HasValue) { w.WriteNull(); return; }
            if (!clockLabels.TryGetValue(frame.Value, out string label))
            {
                if (!timeData.TryGetSingleton(out TimeData data)) { w.WriteNull(); return; }
                // Many requests are first observed in the same simulation tick.
                uint ticks = unchecked(frame.Value - data.m_FirstFrame);
                label = time.GetDateTime(ticks).ToString("HH:mm", CultureInfo.InvariantCulture);
                clockLabels.Add(frame.Value, label);
            }
            uint elapsed = unchecked(simulation.frameIndex - frame.Value);
            w.TypeBegin("CivicServiceTraffic.Time");
            w.PropertyName("clock"); w.Write(label);
            w.PropertyName("minutes"); w.Write((int)(elapsed * 1440L / TimeSystem.kTicksPerDay));
            w.TypeEnd();
        }
    }

    public sealed partial class PickupSystem
    {
        internal void AddTransportStatus(HashSet<Entity> sites, Action<Entity, Entity, Entity, Entity, string> append)
        {
            foreach (var pair in cases)
            {
                var pickup = pair.Value.Pickup;
                if (!sites.Contains(pickup.Building) && !sites.Contains(pickup.Anchor)) continue;
                Entity seated = Entity.Null;
                if (TryRead(pair.Key, out Game.Citizens.CurrentTransport transport) &&
                    TryRead(transport.m_CurrentTransport, out Game.Creatures.CurrentVehicle seat) &&
                    (seat.m_Flags & Game.Creatures.CreatureVehicleFlags.Ready) != 0 &&
                    TryRead(seat.m_Vehicle, out Game.Vehicles.Hearse _))
                    seated = seat.m_Vehicle;
                bool currentRequest = TryRead(pair.Key, out Game.Citizens.HealthProblem health) &&
                    health.m_HealthcareRequest == pickup.Request && !EntityManager.HasComponent<Deleted>(pickup.Request);
                Entity handler = currentRequest && TryRead(pickup.Request, out Dispatched dispatch)
                    ? dispatch.m_Handler : Entity.Null;
                // A seat or current dispatch takes precedence over the vehicle from an earlier tick.
                var vehicle = seated != Entity.Null ? seated :
                    TryRead(handler, out Game.Vehicles.Hearse _) ? handler : pickup.Vehicle;
                if (!TryRead(vehicle, out Game.Vehicles.Hearse live) || EntityManager.HasComponent<Deleted>(vehicle)) continue;
                Entity owner = TryRead(vehicle, out Owner home) ? home.m_Owner : Entity.Null;
                var state = HearseStatus(pair.Key, pickup.Request, vehicle, seated, handler, owner, live);
                if (state != null) append(pickup.Building, pickup.Request, pair.Key, vehicle, state);
            }
        }

        private static string HearseStatus(Entity person, Entity request, Entity vehicle, Entity seated,
            Entity handler, Entity owner, Game.Vehicles.Hearse live)
        {
            if (vehicle == Entity.Null) return null;
            if (seated == vehicle) return "onboard";
            bool samePatient = live.m_TargetCorpse == person;
            if (handler == Entity.Null || (handler != vehicle &&
                (handler != owner || (!samePatient && live.m_TargetRequest != request)))) return null;
            return samePatient && (live.m_State & Game.Vehicles.HearseFlags.AtTarget) != 0 ? "arrived" : "vehicle";
        }
    }
}
