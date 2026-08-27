using System;
using System.IO;
using NUnit.Framework;
using BATTLEOVERRIDE.NetShift.LLAPI;
using BATTLEOVERRIDE.NetShift.LLAPI.Core;
using BATTLEOVERRIDE.NetShift.LLAPI.Recording;
using BATTLEOVERRIDE.NetShift.LLAPI.Transport;
using System.Collections.Generic;
using UnityEngine;

namespace BATTLEOVERRIDE.NetShift.Tests
{
    /// <summary>
    /// Replaces <c>MatchRecorderTests.EmptyTest</c>'s <c>Assert.Pass()</c> - the vacuous test the
    /// replay/desync-gate plan calls out by name as the thing this phase replaces. These exercise
    /// the real capture -> dump -> load round trip through the managed bindings, not just the
    /// native crate directly (see <c>recording_ffi_tests</c> in NetShiftCore/src/lib.rs for the
    /// native-only equivalent).
    ///
    /// A <see cref="NetShiftServer"/> with a bare in-memory transport still creates a real native
    /// context (<see cref="NetShiftPeer.NativeContext"/> does not depend on which
    /// <see cref="ITransport"/> is installed), so these tests get a genuine context without a real
    /// socket. Inbound capture is exercised through
    /// <c>NetShiftCoreNative.netshift_security_check_packet</c> - the same FFI path a
    /// Unity-delegated transport's received bytes flow through - which records unconditionally,
    /// before any transport is installed.
    /// </summary>
    public class NetShiftRecordingTests
    {
        private class NoopTransport : ITransport
        {
            public bool Active;
            public void StartServer() { Active = true; }
            public void ConnectClient() { }
            public void Shutdown() { Active = false; }
            public bool IsActive => Active;
            public void Poll(List<TransportEvent> events) { }
            public void SendOwned(uint connectionId, byte[] ownedBuffer, int length, SendMode mode)
                => System.Buffers.ArrayPool<byte>.Shared.Return(ownedBuffer);
            public void Send(uint connectionId, ArraySegment<byte> data, SendMode mode) { }
            public void Broadcast(ArraySegment<byte> data, SendMode mode) { }
            public void Disconnect(uint connectionId) { }
            public float GetRoundTripTime(uint connectionId) => 0f;
            public float GetPacketLoss(uint connectionId) => 0f;
            public void SetConnectionToken(uint connectionId, object token) { }
            public object GetConnectionToken(uint connectionId) => null;
            public AssertedIdentity? GetAssertedIdentity(uint connectionId) => null;
            public string TransportName => "NoopTransport";
            public void Dispose() { }
        }

        private static string TempPath(string name) => Path.Combine(
            Path.GetTempPath(), $"netshift_recording_test_{name}_{Guid.NewGuid():N}.bin");

        [Test]
        public unsafe void RecorderCapturesInboundTrafficAndLoadedRecordingReadsItBack()
        {
            if (!NetShiftCoreNative.IsBound)
            {
                Assert.Inconclusive("Native library not bound in this test environment.");
                return;
            }

            var go = new GameObject("RecordingTestServer");
            var server = go.AddComponent<NetShiftServer>();
            server.Initialize(new NoopTransport(), new NetShiftServerConfig());

            string path = TempPath("inbound");
            try
            {
                var recorder = new NetShiftRecorder(server);
                Assert.IsFalse(recorder.IsActive);

                Assert.IsTrue(recorder.Start(0f, 0xC0FFEE), "Start must succeed against a freshly-created context.");
                Assert.IsTrue(recorder.IsActive);
                Assert.AreEqual(0, recorder.EntryCount);

                byte[] payload = { 1, 2, 3, 4, 5 };
                fixed (byte* payloadPtr = payload)
                {
                    // Below the security filters, deliberately: this is captured regardless of the
                    // filters' verdict, same as a real dropped/kicked packet would be.
                    NetShiftCoreNative.netshift_security_check_packet(server.NativeContext, 7, payloadPtr, payload.Length);
                }

                Assert.AreEqual(1, recorder.EntryCount, "The inbound packet must have been captured.");
                Assert.IsTrue(recorder.Dump(path));

                using (var loaded = LoadedRecording.Load(path))
                {
                    Assert.AreEqual(1, loaded.EntryCount);
                    Assert.AreEqual(0xC0FFEEu, loaded.PrefabManifestHash);

                    bool validated = loaded.Validate(loaded.AbiVersion, loaded.PrefabManifestHash, out string error);
                    Assert.IsTrue(validated, error);

                    var entry = loaded.GetEntry(0);
                    Assert.AreEqual(RecordingEntryDirection.Inbound, entry.Direction);
                    Assert.AreEqual(7u, entry.ConnectionId);
                    CollectionAssert.AreEqual(payload, entry.Payload);
                }
            }
            finally
            {
                File.Delete(path);
                GameObject.DestroyImmediate(go);
            }
        }

        [Test]
        public void ARecordingWithNoStateHashesReportsAnEmptySequence()
        {
            if (!NetShiftCoreNative.IsBound)
            {
                Assert.Inconclusive("Native library not bound in this test environment.");
                return;
            }

            var go = new GameObject("RecordingTestServer2");
            var server = go.AddComponent<NetShiftServer>();
            server.Initialize(new NoopTransport(), new NetShiftServerConfig());

            string path = TempPath("no_hashes");
            try
            {
                var recorder = new NetShiftRecorder(server);
                Assert.IsTrue(recorder.Start(0f, 0));
                Assert.IsTrue(recorder.Dump(path));

                using (var loaded = LoadedRecording.Load(path))
                {
                    Assert.AreEqual(0, loaded.EntryCount);
                    Assert.AreEqual(0, loaded.GetStateHashSequence().Length);
                }
            }
            finally
            {
                File.Delete(path);
                GameObject.DestroyImmediate(go);
            }
        }

        [Test]
        public unsafe void NoteStateHashAppendsToTheSequenceInTickOrder()
        {
            if (!NetShiftCoreNative.IsBound)
            {
                Assert.Inconclusive("Native library not bound in this test environment.");
                return;
            }

            var go = new GameObject("RecordingTestServer3");
            var server = go.AddComponent<NetShiftServer>();
            server.Initialize(new NoopTransport(), new NetShiftServerConfig());

            string path = TempPath("state_hash");
            try
            {
                var recorder = new NetShiftRecorder(server);
                Assert.IsTrue(recorder.Start(0f, 0));

                // Two entities' bytes, hashed and noted for tick 10.
                byte[] a = { 1, 2, 3 };
                byte[] b = { 4, 5 };
                ulong hash;
                fixed (byte* aPtr = a)
                fixed (byte* bPtr = b)
                {
                    var entities = stackalloc NetShiftCoreNative.FfiEntityStateBytes[2];
                    entities[0] = new NetShiftCoreNative.FfiEntityStateBytes { EntityId = 1, DataLen = (uint)a.Length, DataPtr = aPtr };
                    entities[1] = new NetShiftCoreNative.FfiEntityStateBytes { EntityId = 2, DataLen = (uint)b.Length, DataPtr = bPtr };
                    Assert.AreEqual(1, NetShiftCoreNative.netshift_hash_world_state(entities, 2, &hash));
                }
                NetShiftCoreNative.netshift_recording_note_state_hash(server.NativeContext, 10, hash);

                Assert.IsTrue(recorder.Dump(path));

                using (var loaded = LoadedRecording.Load(path))
                {
                    var sequence = loaded.GetStateHashSequence();
                    Assert.AreEqual(1, sequence.Length);
                    Assert.AreEqual(10u, sequence[0].Tick);
                    Assert.AreEqual(hash, sequence[0].Hash);
                }
            }
            finally
            {
                File.Delete(path);
                GameObject.DestroyImmediate(go);
            }
        }
    }

    /// <summary>
    /// Wired into the same suite <c>playmode_gate.sh</c> already runs, so this is the CI desync
    /// gate's own correctness check (docs/NetShift_Replay_And_Desync_Gate_Plan.md, Phase C): "this
    /// must be able to fail" - perturb one tick's hash and confirm
    /// <see cref="DesyncGate.CompareHashSequences"/> reports that exact tick, not merely "mismatch
    /// somewhere", and that a sustained divergence keeps being reported rather than looking clean
    /// again once it starts. Mirrors <c>a_perturbed_tick_is_seen_by_the_divergence_check_and_accumulates</c>
    /// in NetShiftCore/src/desync.rs.
    /// </summary>
    public class DesyncGateTests
    {
        private static (uint Tick, ulong Hash)[] Sequence(int tickCount, System.Func<uint, ulong> hashForTick)
        {
            var result = new (uint, ulong)[tickCount];
            for (uint i = 0; i < tickCount; i++)
                result[i] = (i, hashForTick(i));
            return result;
        }

        [Test]
        public void IdenticalSequencesReportNoDivergence()
        {
            var sequence = Sequence(50, t => t * 31 + 7);
            var report = DesyncGate.CompareHashSequences(sequence, sequence);
            Assert.IsTrue(report.IsClean);
            Assert.AreEqual(0, report.MismatchCount);
        }

        [Test]
        public void APerturbationFromATickOnwardIsReportedAtThatExactTickAndAccumulates()
        {
            const int tickCount = 900;
            const uint perturbFrom = 200;

            var baseline = Sequence(tickCount, t => t * 31 + 7);
            var candidate = Sequence(tickCount, t => t >= perturbFrom ? t * 31 + 8 : t * 31 + 7);

            var report = DesyncGate.CompareHashSequences(baseline, candidate);

            Assert.AreEqual(perturbFrom, report.FirstMismatchTick,
                "the gate must report the exact tick the divergence started, not an earlier or later one");
            Assert.AreEqual(tickCount - (int)perturbFrom, report.MismatchCount,
                "every tick from the perturbation onward must independently mismatch - a whole-state " +
                "hash has no keyframe to silently resynchronize against");
        }

        [Test]
        public void ATransientOneTickMismatchIsReportedWithoutInflatingTheCount()
        {
            var baseline = Sequence(50, t => t * 31 + 7);
            var candidate = ((uint, ulong)[])baseline.Clone();
            candidate[10] = (candidate[10].Item1, candidate[10].Item2 ^ 0xFFUL);

            var report = DesyncGate.CompareHashSequences(baseline, candidate);
            Assert.AreEqual(10u, report.FirstMismatchTick);
            Assert.AreEqual(1, report.MismatchCount);
        }

        [Test]
        public void ATickMissingFromTheCandidateIsNotCountedAsAMismatch()
        {
            var baseline = Sequence(10, t => t * 31 + 7);
            var candidateList = new List<(uint, ulong)>(baseline);
            candidateList.RemoveAt(5); // a short replay, not a hash disagreement

            var report = DesyncGate.CompareHashSequences(baseline, candidateList.ToArray());
            Assert.IsTrue(report.IsClean,
                "a tick present only in the baseline is a length mismatch, which is the caller's job " +
                "to check separately - it must not be reported as a hash divergence");
        }
    }
}
