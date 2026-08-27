using System;
using System.Collections.Generic;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.TestTools;
using BATTLEOVERRIDE.NetShift.LLAPI;
using BATTLEOVERRIDE.NetShift.LLAPI.Core;
using BATTLEOVERRIDE.NetShift.LLAPI.Transport;
using BATTLEOVERRIDE.NetShift.HLAPI.Core;
using BATTLEOVERRIDE.NetShift.LLAPI.Entities;

namespace BATTLEOVERRIDE.NetShift.Tests
{
    public class StateReplicatorTests
    {
        // Snapshot header: entityCount(4) + ackHint(4) + 16 bytes of alignment padding. Mirrors
        // broadcaster.rs, which starts its record region at offset 24.
        //
        // This builder still described the layout from before per-entity baselines - isKeyframe(1),
        // baseTick(4), entityCount(4), 15 padding - which put the record count at offset 5 while the
        // reader has read it from offset 0 since that change. Every snapshot built here therefore
        // declared 1 record no matter how many were appended, so the multi-record walk below walked
        // one record. Fixed here because the header moved again; called out because a fixture that
        // silently truncates its own input is the shape of test this codebase keeps finding.
        private const int SnapshotHeaderSize = 24;

        /// <summary>
        /// entityId(4) + updateType(1) + payloadLength(4). Mirrors the per-record header the
        /// walker's own guard checks for before it reads one.
        /// </summary>
        private const int RecordHeaderSize = 4 + 1 + 4;

        /// <summary>Snapshot tick every fixture here stamps its packet with.</summary>
        private const uint SnapshotTick = 40;

        /// <summary>
        /// The ack hint the header carries: a frame older than <see cref="SnapshotTick"/>, so an
        /// <c>update_type</c> 3 record has a baseline that is at least well-formed.
        /// </summary>
        private const uint AckHint = 36;

        /// <summary>The despawn <c>update_type</c>, which is the only record type these fixtures
        /// can observe: every other one resolves a prediction component before it does anything,
        /// and these entities deliberately have none.</summary>
        private const byte UpdateTypeDespawn = 2;

        /// <summary>One record as the fixtures describe it, before it is laid out as bytes.</summary>
        private struct Record
        {
            public uint Id;
            public byte UpdateType;
            public int PayloadLength;

            public Record(uint id, byte updateType, int payloadLength)
            {
                Id = id;
                UpdateType = updateType;
                PayloadLength = payloadLength;
            }
        }

        private sealed class NullTransport : ITransport
        {
            public void StartServer() { }
            public void ConnectClient() { }
            public void Shutdown() { }
            public bool IsActive => true;
            public void Poll(List<TransportEvent> events) { }
            public void SendOwned(uint connectionId, byte[] ownedBuffer, int length, SendMode mode)
                => System.Buffers.ArrayPool<byte>.Shared.Return(ownedBuffer);
            public void Send(uint connectionId, ArraySegment<byte> data, SendMode mode) { }
            public void Broadcast(ArraySegment<byte> data, SendMode mode) { }
            public void Disconnect(uint connectionId) { }
            public float GetRoundTripTime(uint connectionId) => 0f;
            public float GetPacketLoss(uint connectionId) => 0f;
            public AssertedIdentity? GetAssertedIdentity(uint connectionId) => null;
            public void SetConnectionToken(uint connectionId, object token) { }
            public object GetConnectionToken(uint connectionId) => null;
            public string TransportName => "NullTransport";
            public void Dispose() { }
        }

        private GameObject _go;
        private NetShiftClient _client;
        private ScenarioPrefabRegistry _prefabs;
        private readonly List<GameObject> _entityGos = new List<GameObject>();

        [SetUp]
        public void SetUp()
        {
            _go = new GameObject("StateReplicatorClient");
            _client = _go.AddComponent<NetShiftClient>();

            // NetShiftEntity.ClientDespawn returns the entity to the pool as well as unregistering
            // it, and dereferences Prefabs to do so. ScenarioPrefabRegistry is the stand-in
            // ReplicatedScenarioTests already uses; nothing here reaches its GetPooled, because
            // every id a non-despawn record names is registered on the client up front.
            _prefabs = new ScenarioPrefabRegistry();
            _client.Prefabs = _prefabs;
            _client.Initialize(new NullTransport(), new NetShiftClientConfig());

            // ClientDespawn is gated on NetShiftClient.Instance.IsRunning, and only ConnectToServer
            // sets that. Without it every despawn record below is a silent no-op and the walk has
            // no observable end again - which is the defect these tests are recovering from. The
            // transport is a null object, so this connects to nothing.
            _client.ConnectToServer();
        }

        [TearDown]
        public void TearDown()
        {
            // Shutdown destroys whatever is still registered; anything a despawn record removed is
            // no longer registered, so it is tracked here instead.
            _client?.Shutdown();
            foreach (var go in _entityGos)
                if (go != null) GameObject.DestroyImmediate(go);
            _entityGos.Clear();
            _prefabs?.Clear();
            if (_go != null) GameObject.DestroyImmediate(_go);
        }

        /// <summary>
        /// Registers a client-side entity under <paramref name="entityId"/>, so a record naming
        /// that id has something to act on.
        ///
        /// <para>No prediction component, deliberately. Every record type except despawn resolves
        /// one before it decodes anything, so these entities still take the "nothing decodes this"
        /// path and the walker's own resync is still what has to land the reader on each subsequent
        /// record boundary. Despawn is the exception - it acts on the identity alone - which is
        /// exactly why it is the observable these tests hang off.</para>
        /// </summary>
        private void RegisterClientEntity(uint entityId)
        {
            var go = new GameObject($"ClientEntity_{entityId}");
            _entityGos.Add(go);
            var entity = go.AddComponent<NetShiftEntity>();
            entity.ClientInitialize(_client, entityId, 0);
            Assert.IsTrue(_client.NetShiftEntities.Exists(entityId),
                $"Entity {entityId} never registered, so its despawn would prove nothing.");
        }

        /// <summary>
        /// Registers every entity a NON-despawn record names, so those records resolve an entity
        /// the client already holds rather than being routed to the prefab registry to fabricate
        /// one. Their ids double as the negative control: nothing in these packets says to despawn
        /// them, so a walk that despawns one has misread a record.
        /// </summary>
        private void RegisterEntitiesNamedByNonDespawnRecords(Record[] records)
        {
            foreach (var record in records)
                if (record.UpdateType != UpdateTypeDespawn) RegisterClientEntity(record.Id);
        }

        private void AssertNonDespawnRecordsLeftTheirEntitiesAlone(Record[] records)
        {
            foreach (var record in records)
            {
                if (record.UpdateType == UpdateTypeDespawn) continue;
                Assert.IsTrue(_client.NetShiftEntities.Exists(record.Id),
                    $"Entity {record.Id} was despawned, and no record in this snapshot says to " +
                    "despawn it. The walk is acting on records it has misread.");
            }
        }

        /// <summary>
        /// Builds a well-formed keyframe snapshot. Each record is (entityId, updateType,
        /// payloadLength, payload-bytes).
        /// </summary>
        private static byte[] BuildSnapshot(params Record[] records)
        {
            var bytes = new List<byte>();
            bytes.AddRange(BitConverter.GetBytes(records.Length));
            bytes.AddRange(BitConverter.GetBytes(AckHint));  // ack hint
            for (int i = 0; i < 16; i++) bytes.Add(0);       // alignment padding
            Assert.AreEqual(SnapshotHeaderSize, bytes.Count, "snapshot header size drifted from the writer's");

            foreach (var record in records)
            {
                bytes.AddRange(BitConverter.GetBytes(record.Id));
                bytes.Add(record.UpdateType);
                bytes.AddRange(BitConverter.GetBytes(record.PayloadLength));
                for (int i = 0; i < record.PayloadLength; i++) bytes.Add((byte)(i & 0xFF));
            }
            return bytes.ToArray();
        }

        /// <summary>
        /// Byte offset one past the end of record <paramref name="index"/> - which is also the
        /// exact cut point at which a truncated packet first contains that record in full.
        /// </summary>
        private static int RecordEnd(Record[] records, int index)
        {
            int end = SnapshotHeaderSize;
            for (int i = 0; i <= index; i++) end += RecordHeaderSize + records[i].PayloadLength;
            return end;
        }

        /// <summary>Byte offset of record <paramref name="index"/>'s payloadLength field.</summary>
        private static int PayloadLengthOffset(Record[] records, int index)
            => RecordEnd(records, index) - records[index].PayloadLength - 4;

        [Test]
        public void StateReplicator_CanBeCreated()
        {
            using (var replicator = new StateReplicator(_client))
            {
                Assert.IsNotNull(replicator);
            }
        }

        [Test]
        public void WalksEveryRecord_AcrossMixedPayloadLengths()
        {
            // Deliberately varied lengths, including a zero-length despawn between two payloads and
            // both delta types (0 names its own baseline, 3 takes the header's ack hint and so is a
            // byte narrower before its state payload): an off-by-one in the boundary arithmetic
            // shows up as the walker desynchronising here.
            var records = new[]
            {
                new Record(10u, 0, 12),
                new Record(11u, UpdateTypeDespawn, 0),
                new Record(12u, 3, 37),
                new Record(13u, 1, 64),
                new Record(14u, 3, 5),
                new Record(15u, UpdateTypeDespawn, 0),
            };

            // The last record is what makes this test able to fail. Entity 15 is registered on the
            // client, so reaching that record despawns it and stopping anywhere earlier does not.
            // The assertion this replaces was HandleStateSnapshot's return value, which is true for
            // any snapshot newer than the last one - including one whose walk broke out at record 1.
            RegisterEntitiesNamedByNonDespawnRecords(records);
            RegisterClientEntity(15u);

            byte[] snapshot = BuildSnapshot(records);

            using (var replicator = new StateReplicator(_client))
            {
                Assert.IsTrue(
                    replicator.HandleStateSnapshot(new ArraySegment<byte>(snapshot), SnapshotTick, 0),
                    "A well-formed snapshot must be accepted.");
            }

            Assert.IsFalse(_client.NetShiftEntities.Exists(15u),
                "The despawn in the LAST of six records never fired, so the walk stopped short of " +
                "it. Every record before it is a different width, so this is the boundary " +
                "arithmetic desynchronising - or the record count being read from the wrong offset.");

            AssertNonDespawnRecordsLeftTheirEntitiesAlone(records);
        }

        /// <summary>
        /// Truncation fuzz. The reader used to advance by whatever a codec consumed rather than by
        /// the transmitted payloadLength, and the per-record header guard checked for 5 bytes when
        /// the header is 9 - so a packet cut mid-header walked off the end instead of stopping.
        /// Every cut point has to terminate cleanly.
        ///
        /// <para>"Cleanly" used to mean only "without throwing", which a walk that stops at record
        /// one satisfies at every cut point. Two of the records despawn a registered entity, and
        /// the wire format says exactly which cuts reach them: a record is acted on if and only if
        /// the cut leaves its whole 9-byte header, and its payload, inside the packet. So the
        /// assertion is now where the walk stopped, to the byte.</para>
        /// </summary>
        [Test]
        public void TruncatedSnapshot_TerminatesCleanlyAtEveryCutPoint()
        {
            var records = new[]
            {
                new Record(20u, 0, 16),
                new Record(21u, 1, 48),
                new Record(22u, UpdateTypeDespawn, 0),   // mid-walk despawn
                new Record(23u, 3, 9),
                new Record(24u, UpdateTypeDespawn, 0),   // only the untruncated packet reaches this
            };
            byte[] full = BuildSnapshot(records);

            RegisterEntitiesNamedByNonDespawnRecords(records);
            RegisterClientEntity(22u);
            RegisterClientEntity(24u);

            int midDespawnCut = RecordEnd(records, 2);
            int lastDespawnCut = RecordEnd(records, 4);
            Assert.AreEqual(full.Length, lastDespawnCut,
                "The last record does not end at the end of the packet, so the cut points below " +
                "describe a layout this fixture is not building.");

            // A truncated packet is a legitimate runtime condition, and the parser reports it rather
            // than throwing. Assert on the absence of an exception, not on log silence.
            LogAssert.ignoreFailingMessages = true;
            try
            {
                for (int cut = 0; cut <= full.Length; cut++)
                {
                    using (var replicator = new StateReplicator(_client))
                    {
                        var truncated = new ArraySegment<byte>(full, 0, cut);

                        int cutPoint = cut;
                        Assert.DoesNotThrow(
                            () => replicator.HandleStateSnapshot(truncated, SnapshotTick, 0),
                            $"Truncating the snapshot to {cutPoint} of {full.Length} bytes threw.");
                    }

                    AssertDespawnedExactlyAt(22u, cut, midDespawnCut);
                    AssertDespawnedExactlyAt(24u, cut, lastDespawnCut);
                }
            }
            finally
            {
                LogAssert.ignoreFailingMessages = false;
            }

            AssertNonDespawnRecordsLeftTheirEntitiesAlone(records);
        }

        /// <summary>
        /// The cut loop ascends, so an entity despawned at its own cut point stays despawned for
        /// every later one. That makes "still registered" and "cut &lt; boundary" the same
        /// statement at every iteration, and it fails in both directions.
        /// </summary>
        private void AssertDespawnedExactlyAt(uint entityId, int cut, int despawnCut)
        {
            bool shouldSurvive = cut < despawnCut;
            Assert.AreEqual(shouldSurvive, _client.NetShiftEntities.Exists(entityId),
                shouldSurvive
                    ? $"Cut to {cut} bytes, short of the {despawnCut} the record despawning entity " +
                      $"{entityId} needs, and it was despawned anyway - the walk acted on a record " +
                      "the packet does not fully contain."
                    : $"Cut to {cut} bytes, which contains the record despawning entity {entityId} " +
                      $"in full (it ends at {despawnCut}), and the entity survived - the walk " +
                      "stopped before a record that is entirely present.");
        }

        /// <summary>
        /// A record claiming more payload than the packet holds must stop the walk, not be trusted.
        /// Without the payload bounds check this seeks past the end of the stream.
        ///
        /// <para><c>int.MaxValue</c> specifically, because that is where the bound leaked:
        /// <c>payloadStart + int.MaxValue</c> overflows to about -2^31, which is neither a negative
        /// length nor an end past the buffer, so the guard passed it, <c>SeekSet</c> accepted the
        /// negative position, and the next record read from <c>basePtr - 2^31</c>. Reverting that
        /// guard and running this test segfaults the editor, which is what the value is chosen to
        /// reach - a length merely larger than the packet stops the walk without overflowing and
        /// says nothing about it. Reachable only with a record AFTER the corrupt one, which is why
        /// a fixture carrying a single record never saw it.</para>
        /// </summary>
        [Test]
        public void RecordClaimingOversizedPayload_StopsTheWalk()
        {
            AssertCorruptPayloadLengthStopsTheWalk(int.MaxValue, "An oversized payloadLength");
        }

        /// <summary>
        /// A negative payloadLength would move the reader BACKWARDS, re-parsing the same bytes
        /// forever. Cheap to send and free to guard against.
        /// </summary>
        [Test]
        public void RecordClaimingNegativePayload_StopsTheWalk()
        {
            AssertCorruptPayloadLengthStopsTheWalk(-64, "A negative payloadLength");
        }

        /// <summary>
        /// Both corruption tests are one experiment with a different bad number in record 0's
        /// payloadLength field: a two-record snapshot whose second record despawns a registered
        /// entity. That despawn is what makes "stops the walk" observable - a walk that trusts the
        /// bad length either seeks past the end of the stream or rewinds into bytes it already
        /// read, and either way it does not arrive at record 1 as a record boundary.
        ///
        /// <para>The control run is the other half of the claim. "The sentinel survived" only means
        /// "the walk stopped" if the same fixture, uncorrupted, despawns one - otherwise this
        /// passes just as happily against a walk that never starts, which is what the assertion it
        /// replaces did.</para>
        /// </summary>
        private void AssertCorruptPayloadLengthStopsTheWalk(int badPayloadLength, string what)
        {
            const uint ControlSentinel = 90u;
            const uint CorruptSentinel = 91u;
            RegisterClientEntity(ControlSentinel);
            RegisterClientEntity(CorruptSentinel);

            var control = new[]
            {
                new Record(30u, 0, 8),
                new Record(ControlSentinel, UpdateTypeDespawn, 0),
            };
            using (var replicator = new StateReplicator(_client))
            {
                replicator.HandleStateSnapshot(
                    new ArraySegment<byte>(BuildSnapshot(control)), SnapshotTick, 0);
            }
            Assert.IsFalse(_client.NetShiftEntities.Exists(ControlSentinel),
                "The uncorrupted control packet did not despawn its sentinel, so nothing below " +
                "distinguishes a walk that stopped at the corrupt record from one that never ran.");

            var corrupt = new[]
            {
                new Record(30u, 0, 8),
                new Record(CorruptSentinel, UpdateTypeDespawn, 0),
            };
            byte[] snapshot = BuildSnapshot(corrupt);
            BitConverter.GetBytes(badPayloadLength).CopyTo(snapshot, PayloadLengthOffset(corrupt, 0));

            LogAssert.ignoreFailingMessages = true;
            try
            {
                using (var replicator = new StateReplicator(_client))
                {
                    Assert.DoesNotThrow(
                        () => replicator.HandleStateSnapshot(
                            new ArraySegment<byte>(snapshot), SnapshotTick, 0),
                        $"{what} must stop the walk, not throw.");
                }
            }
            finally
            {
                LogAssert.ignoreFailingMessages = false;
            }

            Assert.IsTrue(_client.NetShiftEntities.Exists(CorruptSentinel),
                $"{what} did not stop the walk: the record after it was acted on, which means the " +
                "reader carried on from a boundary the packet never described.");
        }

        // ------------------------------------------------------------------
        // Reordered arrival
        //
        // Jitter reorders snapshots on any real link, and a snapshot behind the newest one is not
        // behind the RENDER clock, which the interpolator deliberately holds
        // RenderDelayBehindSnapshotTicks further back. Dropping it left a hole in the control-point
        // lattice that the server - whose hitbox history holds every tick - does not have, so the
        // two sides then blended across different spacings. See the doc comment on
        // HandleStateSnapshot, and NetShiftCore/examples/lattice_divergence.rs for what the
        // mismatch costs.
        // ------------------------------------------------------------------

        /// <summary>
        /// A packet that decodes cleanly and changes nothing: one despawn record naming an id no
        /// client here holds. Used to move <see cref="StateReplicator.LastSnapshotTick"/> to a
        /// chosen tick without any record having a side effect worth confusing with the assertion.
        /// </summary>
        private static ArraySegment<byte> InertSnapshot()
            => new ArraySegment<byte>(BuildSnapshot(new Record(9999u, UpdateTypeDespawn, 0)));

        /// <summary>
        /// <see cref="RegisterClientEntity"/> plus a prediction component, so records that resolve
        /// one before decoding actually reach it. The component order is load-bearing: the
        /// behaviour's Awake runs synchronously inside AddComponent and resolves Identity from the
        /// entity, so the entity has to be there first.
        /// </summary>
        private void RegisterPredictedClientEntity(uint entityId)
        {
            var go = new GameObject($"PredictedClientEntity_{entityId}");
            _entityGos.Add(go);
            var entity = go.AddComponent<NetShiftEntity>();
            go.AddComponent<ReplicatedScenarioBehaviour>();
            entity.ClientInitialize(_client, entityId, 0);
            Assert.IsNotNull(entity.EntityPrediction,
                "No prediction component resolved, so every delta record below would be skipped " +
                "before it reached the branch under test.");
        }

        [Test]
        public void ReorderedSnapshot_IsApplied_AndLeavesTheAckOnTheNewest()
        {
            using (var replicator = new StateReplicator(_client))
            {
                Assert.IsTrue(replicator.HandleStateSnapshot(InertSnapshot(), 10, 0));
                Assert.IsTrue(replicator.HandleStateSnapshot(InertSnapshot(), 12, 0));
                Assert.AreEqual(12u, replicator.LastSnapshotTick);

                Assert.IsTrue(
                    replicator.HandleStateSnapshot(InertSnapshot(), 11, 0),
                    "Tick 11 arrived behind 12, which on a jittery link is ordinary. The render " +
                    "clock has not reached it yet, so it is the missing control point - not rubbish.");

                Assert.AreEqual(1, replicator.LateSnapshotsApplied,
                    "The snapshot was accepted, but not down the reordered path - so this test " +
                    "would keep passing if that path were removed.");
                Assert.AreEqual(0, replicator.LateSnapshotsDiscarded);

                Assert.AreEqual(12u, replicator.LastSnapshotTick,
                    "Applying a reordered snapshot must not walk the ack backwards: " +
                    "LastSnapshotTick is what the client tells the server it has, and it is a " +
                    "high-water mark.");
            }
        }

        [Test]
        public void DuplicateSnapshot_IsRejected()
        {
            using (var replicator = new StateReplicator(_client))
            {
                Assert.IsTrue(replicator.HandleStateSnapshot(InertSnapshot(), 10, 0));
                Assert.IsFalse(
                    replicator.HandleStateSnapshot(InertSnapshot(), 10, 0),
                    "The same tick twice is a duplicate, not a reordered arrival; applying it " +
                    "again is wasted work on state the client already holds.");

                Assert.AreEqual(1, replicator.LateSnapshotsDiscarded);
                Assert.AreEqual(0, replicator.LateSnapshotsApplied);
            }
        }

        [Test]
        public void SnapshotTooLateToBeUseful_IsRejected()
        {
            using (var replicator = new StateReplicator(_client))
            {
                Assert.IsTrue(replicator.HandleStateSnapshot(InertSnapshot(), 10, 0));
                Assert.IsTrue(replicator.HandleStateSnapshot(InertSnapshot(), 200, 0));

                // Asserted through the counter rather than the log line: LogShift queues and
                // flushes asynchronously, so LogAssert.Expect cannot see a warning raised
                // synchronously inside the call under test - and the counter is the computed value
                // anyway.
                LogAssert.ignoreFailingMessages = true;
                try
                {
                    Assert.IsFalse(
                        replicator.HandleStateSnapshot(InertSnapshot(), 11, 0),
                        "189 ticks late is not reordering. Nothing can still read it: the render " +
                        "clock passed that instant seconds ago and every buffer has wrapped over it.");
                }
                finally
                {
                    LogAssert.ignoreFailingMessages = false;
                }

                Assert.AreEqual(1, replicator.LateSnapshotsDiscarded,
                    "The snapshot was refused, but not on the too-late path - so this test is " +
                    "passing for the wrong reason and would keep passing if that path were removed.");
                Assert.AreEqual(0, replicator.LateSnapshotsApplied);
                Assert.AreEqual(200u, replicator.LastSnapshotTick);
            }
        }

        /// <summary>
        /// A late snapshot contributes state, never membership: its view of which entities exist is
        /// stale by definition, and a newer packet has already delivered the authoritative one.
        /// Without this, a despawn replayed out of order removes an entity a newer packet has since
        /// re-established - and a spawn replayed out of order resurrects one a newer packet killed.
        /// </summary>
        [Test]
        public void LateSnapshot_CarriesStateButNotMembership()
        {
            const uint InOrderVictim = 21u;
            const uint LateVictim = 22u;
            RegisterClientEntity(InOrderVictim);
            RegisterClientEntity(LateVictim);

            using (var replicator = new StateReplicator(_client))
            {
                // Control: the identical record, in order, does despawn. Without this the
                // assertion below cannot tell "membership was suppressed" from "despawn records
                // never work in this fixture".
                Assert.IsTrue(replicator.HandleStateSnapshot(
                    new ArraySegment<byte>(BuildSnapshot(new Record(InOrderVictim, UpdateTypeDespawn, 0))),
                    10, 0));
                Assert.IsFalse(_client.NetShiftEntities.Exists(InOrderVictim),
                    "The in-order despawn did nothing, so this fixture cannot observe membership " +
                    "at all and the assertion below would pass vacuously.");

                Assert.IsTrue(replicator.HandleStateSnapshot(InertSnapshot(), 12, 0));

                Assert.IsTrue(replicator.HandleStateSnapshot(
                    new ArraySegment<byte>(BuildSnapshot(new Record(LateVictim, UpdateTypeDespawn, 0))),
                    11, 0),
                    "The reordered packet is still applied - its STATE is the point.");
                Assert.AreEqual(1, replicator.LateSnapshotsApplied);

                Assert.IsTrue(_client.NetShiftEntities.Exists(LateVictim),
                    "A reordered packet despawned an entity. Its membership view is older than one " +
                    "the client has already acted on, so a spawn since delivered would be undone.");
            }
        }

        /// <summary>
        /// A delta whose baseline the client no longer holds is undecodable either way. The
        /// difference is what it says about the LIVE stream: from the newest snapshot it means the
        /// chain is broken and a keyframe is needed, which <c>LastSnapshotTick = 0</c> asks for.
        /// From a reordered one it means nothing at all - the newest snapshot is still current and
        /// its baseline chain is intact - and resetting the ack there would turn ordinary
        /// reordering into a keyframe storm on exactly the links that reorder most.
        /// </summary>
        [Test]
        public void ReorderedDeltaWithAMissingBaseline_DoesNotDemandAKeyframe()
        {
            const uint EntityId = 90u;
            RegisterPredictedClientEntity(EntityId);

            // update_type 3 takes its baseline from the header's ack hint (36) rather than naming
            // one, and this entity holds no state at 36 - so ClientReconcileDelta refuses it before
            // decoding anything, which is the "baseline I no longer hold" case without needing a
            // hand-built state payload.
            var orphanDelta = new ArraySegment<byte>(BuildSnapshot(new Record(EntityId, 3, 12)));

            LogAssert.ignoreFailingMessages = true;
            try
            {
                using (var replicator = new StateReplicator(_client))
                {
                    // Control: in order, the same record DOES demand keyframes.
                    Assert.IsTrue(replicator.HandleStateSnapshot(orphanDelta, 40, 0));
                    Assert.AreEqual(0u, replicator.AckTick,
                        "An in-order delta whose baseline is missing must reset the ack to request " +
                        "keyframes. It did not, so the assertion below is not measuring a " +
                        "difference between the two paths.");

                    // The ACK resets; the newest-tick-seen does NOT. Those were the same field until
                    // it turned out that zeroing the newest tick also switched off the reordering
                    // guard - isLate is `LastSnapshotTick != 0 && ...`, so a keyframe request let
                    // the next stale packet through as current, and a remote entity jumped
                    // backwards. Asserting both here is what keeps them separate.
                    Assert.AreEqual(40u, replicator.LastSnapshotTick,
                        "Requesting keyframes must not erase which tick is newest - that is what " +
                        "the late-snapshot guard is measured against.");
                    Assert.IsTrue(replicator.NeedsKeyframes);

                    Assert.IsTrue(replicator.HandleStateSnapshot(InertSnapshot(), 42, 0));
                    Assert.AreEqual(42u, replicator.LastSnapshotTick);
                    Assert.IsFalse(replicator.NeedsKeyframes,
                        "a current snapshot that decoded against every baseline it named means the " +
                        "missing state has been resupplied, so the request must stop");
                    Assert.AreEqual(42u, replicator.AckTick);

                    Assert.IsTrue(replicator.HandleStateSnapshot(orphanDelta, 41, 0));
                    Assert.AreEqual(1, replicator.LateSnapshotsApplied);
                    Assert.AreEqual(42u, replicator.AckTick,
                        "The ack was reset from a packet that is already stale, so the client will " +
                        "now demand a full keyframe for every entity because a snapshot it had " +
                        "already superseded could not be decoded.");
                    Assert.AreEqual(42u, replicator.LastSnapshotTick,
                        "a reordered packet must not become the newest tick seen");
                }
            }
            finally
            {
                LogAssert.ignoreFailingMessages = false;
            }
        }
    }
}
