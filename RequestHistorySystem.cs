using System.Collections.Generic;
using Colossal.Serialization.Entities;
using Game;
using Game.Common;
using Game.Pathfind;
using Game.SceneFlow;
using Game.Simulation;
using Game.Tools;
using Unity.Collections;
using Unity.Entities;

namespace CivicServiceTraffic
{
    public sealed partial class RequestHistorySystem : GameSystemBase, IDefaultSerializable
    {
        public struct Observation
        {
            public uint FirstSeen, LastFailure, LastPathFailure;
            public bool HasTimedFailure, HasPathFailure;
            internal byte FailCount;
            internal bool PathFailed;
        }

        private readonly Dictionary<Entity, Observation> records = new Dictionary<Entity, Observation>();
        private readonly HashSet<Entity> active = new HashSet<Entity>();
        private readonly List<Entity> expired = new List<Entity>();
        private SimulationSystem simulation;
        private EntityQuery requests;
        private uint lastSweep;
        private bool scanned;

        public bool TryGet(Entity request, out Observation observation) => records.TryGetValue(request, out observation);

        protected override void OnCreate()
        {
            base.OnCreate();
            simulation = World.GetOrCreateSystemManaged<SimulationSystem>();
            requests = GetEntityQuery(new EntityQueryDesc {
                All = new[] { ComponentType.ReadOnly<ServiceRequest>() },
                Any = new[] { ComponentType.ReadOnly<HealthcareRequest>(), ComponentType.ReadOnly<GarbageCollectionRequest>(),
                    ComponentType.ReadOnly<PostVanRequest>(), ComponentType.ReadOnly<FireRescueRequest>(),
                    ComponentType.ReadOnly<PoliceEmergencyRequest>(), ComponentType.ReadOnly<PolicePatrolRequest>() },
                None = new[] { ComponentType.ReadOnly<Deleted>(), ComponentType.ReadOnly<Temp>() }
            });
        }

        public override int GetUpdateInterval(SystemUpdatePhase phase) => 64;

        protected override void OnGamePreload(Purpose purpose, GameMode mode)
        {
            base.OnGamePreload(purpose, mode);
            SetDefaults(default);
        }

        protected override void OnUpdate()
        {
            if (!GameManager.instance.gameMode.IsGame()) return;
            uint frame = simulation.frameIndex;
            bool sweep = !scanned || unchecked(frame - lastSweep) >= 1024;
            requests.CompleteDependency();
            EntityManager.CompleteDependencyBeforeRO<PathInformation>();
            var calls = GetComponentTypeHandle<ServiceRequest>(true);
            var paths = GetComponentTypeHandle<PathInformation>(true);
            var entityType = GetEntityTypeHandle();
            using (var chunks = requests.ToArchetypeChunkArray(Allocator.Temp))
            {
                foreach (var chunk in chunks)
                {
                    bool hasPaths = chunk.Has(ref paths);
                    if (!sweep && !chunk.DidOrderChange(LastSystemVersion) && !chunk.DidChange(ref calls, LastSystemVersion)
                        && !(hasPaths && chunk.DidChange(ref paths, LastSystemVersion))) continue;
                    var ids = chunk.GetNativeArray(entityType);
                    var data = chunk.GetNativeArray(ref calls);
                    var results = hasPaths ? chunk.GetNativeArray(ref paths) : default;
                    for (int i = 0; i < ids.Length; i++)
                    {
                        var id = ids[i];
                        if ((data[i].m_Flags & ServiceRequestFlags.Reversed) != 0)
                        {
                            records.Remove(id);
                            continue;
                        }
                        if (sweep) active.Add(id);
                        bool failed = hasPaths && (results[i].m_State & PathFlags.Failed) != 0;
                        Observe(id, frame, data[i].m_FailCount, failed);
                    }
                }
            }
            if (sweep)
            {
                foreach (var id in records.Keys)
                    if (!active.Contains(id)) expired.Add(id);
                foreach (var id in expired) records.Remove(id);
                active.Clear();
                expired.Clear();
                scanned = true;
                lastSweep = frame;
            }
        }

        private void Observe(Entity id, uint frame, byte failures, bool pathFailed)
        {
            bool known = records.TryGetValue(id, out var observation);
            if (!known) observation.FirstSeen = frame;
            else if (failures == observation.FailCount && pathFailed == observation.PathFailed) return;
            // A preexisting counter does not tell us when those failures occurred.
            if (known && failures > observation.FailCount)
            {
                observation.LastFailure = frame;
                observation.HasTimedFailure = true;
            }
            if (pathFailed && !observation.PathFailed)
            {
                observation.LastPathFailure = frame;
                observation.HasPathFailure = true;
            }
            observation.FailCount = failures;
            observation.PathFailed = pathFailed;
            records[id] = observation;
        }

        public void SetDefaults(Context context)
        {
            records.Clear();
            active.Clear();
            expired.Clear();
            scanned = false;
        }

        public void Serialize<TWriter>(TWriter writer) where TWriter : IWriter
        {
            writer.Write(records.Count);
            foreach (var pair in records)
            {
                writer.Write(pair.Key);
                var value = pair.Value;
                writer.Write(value.FirstSeen);
                writer.Write(value.FailCount);
                writer.Write(value.HasTimedFailure);
                writer.Write(value.LastFailure);
                writer.Write(value.PathFailed);
                writer.Write(value.HasPathFailure);
                writer.Write(value.LastPathFailure);
            }
        }

        public void Deserialize<TReader>(TReader reader) where TReader : IReader
        {
            SetDefaults(default);
            reader.Read(out int count);
            for (int i = 0; i < count; i++)
            {
                reader.Read(out Entity id);
                Observation value = default;
                reader.Read(out value.FirstSeen);
                reader.Read(out value.FailCount);
                reader.Read(out value.HasTimedFailure);
                reader.Read(out value.LastFailure);
                reader.Read(out value.PathFailed);
                reader.Read(out value.HasPathFailure);
                reader.Read(out value.LastPathFailure);
                if (id != Entity.Null) records[id] = value;
            }
        }
    }
}
