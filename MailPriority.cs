using System;
using System.Collections.Generic;
using Colossal.Serialization.Entities;
using Game.Buildings;
using Game.Prefabs;
using MailBox = Game.Routes.MailBox;
using Game.Simulation;
using Unity.Collections;
using Unity.Entities;
using UnityEngine;

namespace CivicServiceTraffic
{
    public sealed partial class CollectionPrioritySystem : IDefaultSerializable
    {
        private struct MailWait
        {
            public int Amount;
            public uint Since;
        }

        private SimulationSystem simulation;
        // Track the site and service direction across request replacements. Only outstanding
        // directions observed in the latest scan are carried forward or written to the save.
        private Dictionary<(Entity Site, PostVanRequestFlags Direction), MailWait> mailWaits =
            new Dictionary<(Entity, PostVanRequestFlags), MailWait>();
        private Dictionary<(Entity Site, PostVanRequestFlags Direction), MailWait> currentWaits =
            new Dictionary<(Entity, PostVanRequestFlags), MailWait>();

        private void RefreshMail(PostConfigurationData parameters)
        {
            mailRequests.CompleteDependency();
            EntityManager.CompleteDependencyBeforeRO<MailProducer>();
            EntityManager.CompleteDependencyBeforeRO<MailBox>();
            EntityManager.CompleteDependencyBeforeRO<PrefabRef>();
            EntityManager.CompleteDependencyBeforeRO<MailBoxData>();
            var services = GetComponentTypeHandle<ServiceRequest>(true);
            var calls = GetComponentLookup<PostVanRequest>(false);
            var producers = GetComponentLookup<MailProducer>(true);
            var boxes = GetComponentLookup<MailBox>(true);
            var prefabs = GetComponentLookup<PrefabRef>(true);
            var boxData = GetComponentLookup<MailBoxData>(true);
            uint frame = simulation.frameIndex;
            int minimum = Math.Max(1, parameters.m_MailAccumulationTolerance);

            var entityType = GetEntityTypeHandle();
            var callType = GetComponentTypeHandle<PostVanRequest>(true);
            using (var chunks = mailRequests.ToArchetypeChunkArray(Allocator.Temp))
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
                        var site = call.m_Target;
                        int amount, capacity = parameters.m_MaxMailAccumulation;
                        float score;
                        if ((call.m_Flags & PostVanRequestFlags.BuildingTarget) != 0)
                        {
                            if (!producers.TryGetComponent(site, out var producer) ||
                                (producer.m_MailRequest != Entity.Null && producer.m_MailRequest != request)) continue;
                            int sending = (call.m_Flags & PostVanRequestFlags.Collect) != 0 ? producer.m_SendingMail : 0;
                            int receiving = (call.m_Flags & PostVanRequestFlags.Deliver) != 0 ? producer.receivingMail : 0;
                            amount = Math.Max(sending, receiving);
                            float collect = ObserveMail(site, PostVanRequestFlags.Collect, sending, capacity, minimum, frame);
                            float deliver = ObserveMail(site, PostVanRequestFlags.Deliver, receiving, capacity, minimum, frame);
                            score = Math.Max(collect, deliver);
                        }
                        else if ((call.m_Flags & PostVanRequestFlags.MailBoxTarget) != 0)
                        {
                            if (!boxes.TryGetComponent(site, out var box) ||
                                (box.m_CollectRequest != Entity.Null && box.m_CollectRequest != request)) continue;
                            amount = box.m_MailAmount;
                            if (prefabs.TryGetComponent(site, out var prefab) &&
                                boxData.TryGetComponent(prefab.m_Prefab, out var data) && data.m_MailCapacity > 0)
                                capacity = data.m_MailCapacity;
                            score = ObserveMail(site, PostVanRequestFlags.MailBoxTarget, amount, capacity, minimum, frame);
                        }
                        else continue;

                        if (score > 0f) mail.Scores[request] = score;
                        ushort priority = MailVehiclePriority(score, amount);
                        if (priority == call.m_Priority) continue;
                        if (score > 0f && !mail.LoggedPriority)
                        {
                            Debug.Log($"[CivicServiceTraffic.Priority] mail {site} request {request} amount {amount}/{capacity}, score {score:F3}, vehicle priority {call.m_Priority} -> {priority}");
                            mail.LoggedPriority = true;
                        }
                        call.m_Priority = priority;
                        calls[request] = call;
                    }
                }
            }
            FinishMailScan();
        }

        private float ObserveMail(Entity site, PostVanRequestFlags direction, int amount, int capacity, int minimum, uint frame)
        {
            if (amount <= 0 || amount < minimum) return 0f;
            var key = (site, direction);
            if (!mailWaits.TryGetValue(key, out var wait) || amount < wait.Amount) wait.Since = frame;
            wait.Amount = amount;
            currentWaits[key] = wait;
            return MailScore(amount, capacity, unchecked(frame - wait.Since));
        }

        private void FinishMailScan()
        {
            var previous = mailWaits;
            mailWaits = currentWaits;
            currentWaits = previous;
            currentWaits.Clear();
        }

        internal bool TryGetMailWait(Entity site, PostVanRequestFlags direction, out uint since)
        {
            bool found = mailWaits.TryGetValue((site, direction), out var wait);
            since = wait.Since;
            return found;
        }

        private static float MailScore(int amount, int capacity, uint waitedFrames)
        {
            if (amount <= 0) return 0f;
            float fill = Math.Min(1f, (float)amount / Math.Max(1, capacity));
            // Six simulation hours of unserved demand weigh as much as one full load.
            float pressure = fill + waitedFrames / (TimeSystem.kTicksPerDay / 4f);
            return pressure / (1f + pressure);
        }

        private static ushort MailVehiclePriority(float score, int amount)
        {
            if (score <= 0f) return (ushort)Math.Min(ushort.MaxValue, Math.Max(0, amount));
            return (ushort)Math.Max(1, Math.Min(ushort.MaxValue, (int)Math.Round(score * ushort.MaxValue)));
        }

        public void SetDefaults(Context context)
        {
            mailWaits.Clear();
            currentWaits.Clear();
        }

        public void Serialize<TWriter>(TWriter writer) where TWriter : IWriter
        {
            writer.Write(mailWaits.Count);
            foreach (var pair in mailWaits)
            {
                writer.Write(pair.Key.Site);
                writer.Write((byte)pair.Key.Direction);
                writer.Write(pair.Value.Amount);
                writer.Write(pair.Value.Since);
            }
        }

        public void Deserialize<TReader>(TReader reader) where TReader : IReader
        {
            SetDefaults(default);
            reader.Read(out int count);
            for (int i = 0; i < count; i++)
            {
                reader.Read(out Entity site);
                reader.Read(out byte direction);
                reader.Read(out int amount);
                reader.Read(out uint since);
                if (site != Entity.Null)
                    mailWaits[(site, (PostVanRequestFlags)direction)] = new MailWait { Amount = amount, Since = since };
            }
        }
    }
}
