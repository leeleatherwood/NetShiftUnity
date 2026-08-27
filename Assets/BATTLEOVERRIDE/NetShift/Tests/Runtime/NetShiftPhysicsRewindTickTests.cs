using NUnit.Framework;
using System;
using UnityEngine;
using BATTLEOVERRIDE.NetShift.LLAPI;
using BATTLEOVERRIDE.NetShift.LLAPI.Core;
using BATTLEOVERRIDE.NetShift.LLAPI.Transport;
using BATTLEOVERRIDE.NetShift.LLAPI.Messages;
using BATTLEOVERRIDE.NetShift.LLAPI.Entities;
using BATTLEOVERRIDE.NetShift.LLAPI.Connection;
using BATTLEOVERRIDE.NetShift.LLAPI.LagCompensation;
using BATTLEOVERRIDE.NetShift.HLAPI;

namespace BATTLEOVERRIDE.NetShift.Tests
{
    /// <summary>
    /// Regression tests for the historical tick <see cref="NetShiftPhysics"/> rewinds to when a
    /// query names a player rather than an explicit tick.
    ///
    /// That overload used to re-read the peer's input ring buffer for the render tick. InputBuffer.Get
    /// reports RenderTick 0 on a miss and signals the miss only through the payload segment it returns,
    /// which the overload discarded - so a starved tick was indistinguishable from a client that
    /// genuinely rendered tick 0. Feeding 0 to the clamp resolved it up to the oldest tick the
    /// anti-lag-switch bound allows, granting the MAXIMUM rewind precisely on the ticks where the
    /// server has no idea what the client was looking at. NetShiftServer.ProcessPeerInputs fixed this
    /// for its own call site by only updating peer.LastKnownRenderTick when an input is actually
    /// present; this overload was never updated to match.
    ///
    /// Each test parks a hitbox off the ray for a long stretch and steps it onto the ray only for the
    /// most recent few ticks, so the resolved tick is directly observable as a hit or a miss.
    /// </summary>
    public class NetShiftPhysicsRewindTickTests
    {
        private const ulong TestPlayerId = 7788;
        private const uint TargetEntityId = 4242;

        // The ray, and the two positions the target occupies. OffRay is far enough down +X that the
        // ray cannot reach it at any distance it is cast with.
        private static readonly Vector3 RayOrigin = new Vector3(0f, 0f, -5f);
        private static readonly Vector3 RayDirection = Vector3.forward;
        private const float RayDistance = 20f;
        private static readonly Vector3 OnRayPosition = Vector3.zero;
        private static readonly Vector3 OffRayPosition = new Vector3(1000f, 0f, 0f);

        private GameObject _serverGo;
        private GameObject _clientGo;
        private GameObject _targetGo;
        private NetShiftServer _server;
        private NetShiftClient _client;
        private MemoryTransport _serverTransport;
        private MemoryTransport _clientTransport;
        private HitboxTimeline _targetTimeline;

        [SetUp]
        public void Setup()
        {
            _serverGo = new GameObject("Server");
            _clientGo = new GameObject("Client");

            _server = _serverGo.AddComponent<NetShiftServer>();
            _client = _clientGo.AddComponent<NetShiftClient>();

            var (sTrans, cTrans) = MemoryTransport.CreatePair();
            _serverTransport = sTrans;
            _clientTransport = cTrans;
            _clientTransport.SetRemote(_serverTransport);
        }

        [TearDown]
        public void Teardown()
        {
            if (_targetTimeline != null && _server != null && _server.Rewinder != null)
            {
                _server.Rewinder.Unregister(_targetTimeline);
            }
            _targetTimeline = null;

            if (_client != null) _client.Shutdown();
            if (_server != null) _server.Shutdown();

            if (_targetGo != null) GameObject.DestroyImmediate(_targetGo);
            GameObject.DestroyImmediate(_clientGo);
            GameObject.DestroyImmediate(_serverGo);
            if (_clientTransport != null) GameObject.DestroyImmediate(_clientTransport.gameObject);
            if (_serverTransport != null) GameObject.DestroyImmediate(_serverTransport.gameObject);
        }

        private void AuthenticateClient()
        {
            var serverConfig = new NetShiftServerConfig { MaxHitboxHistoryTicks = 128 };
            serverConfig.EdgeFilter = null;

            var clientConfig = new NetShiftClientConfig { PlayerId = TestPlayerId };
            clientConfig.EdgeFilter = null;

            _server.Initialize(_serverTransport, serverConfig);
            _server.StartServer();

            _client.Initialize(_clientTransport, clientConfig);
            _client.ConnectToServer();

            for (int i = 0; i < 5; i++)
            {
                _server.PlaybackTick();
                _client.PlaybackTick();
            }

            Assert.IsTrue(_client.IsAuthenticated, "Client failed to authenticate for test.");
        }

        private PeerConnection GetTestPeer()
        {
            Assert.IsTrue(_server.Players.TryGetPlayerByPlayerId(TestPlayerId, out var player),
                $"PlayerId {TestPlayerId} is not registered on the server.");
            var peer = _server.Connections.GetByConnectionId(player.ConnectionId);
            Assert.IsNotNull(peer, $"No PeerConnection for connection {player.ConnectionId}.");
            return peer;
        }

        /// <summary>
        /// Builds a single-box hitbox timeline and registers it with the server's rewinder. Mirrors
        /// the construction the other lag-compensation tests use: the components are added by hand,
        /// so their Awake has to be invoked explicitly.
        /// </summary>
        private void RegisterTarget()
        {
            _targetGo = new GameObject("Target");
            _targetTimeline = _targetGo.AddComponent<HitboxTimeline>();
            _targetTimeline.EntityId = TargetEntityId;

            var partGo = new GameObject("Torso");
            partGo.transform.SetParent(_targetGo.transform);
            partGo.transform.localPosition = Vector3.zero;

            var box = partGo.AddComponent<BoxCollider>();
            box.size = Vector3.one;

            var part = partGo.AddComponent<HitboxPart>();
            part.Type = HitboxType.Torso;

            typeof(HitboxPart).GetMethod("Awake", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)
                .Invoke(part, null);
            typeof(HitboxTimeline).GetMethod("Awake", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)
                .Invoke(_targetTimeline, null);

            _server.Rewinder.Register(_targetTimeline);
        }

        private void MoveTarget(Vector3 position)
        {
            _targetGo.transform.position = position;
            UnityEngine.Physics.SyncTransforms();
        }

        private void RunServerTicks(int count)
        {
            for (int i = 0; i < count; i++)
            {
                _server.PlaybackTick();
            }
        }

        /// <summary>
        /// ExecuteTick records its tick inside OnTick and only then advances the counter, so once
        /// PlaybackTick returns the newest recorded tick is Tick.CurrentTick - 1. Gameplay code runs
        /// its queries mid-tick, after the server has recorded the tick it is executing - record the
        /// present tick here too so the query lands on a real sample instead of leaning on the
        /// native compensator's clamp-to-newest fallback.
        /// </summary>
        private void RecordPresentTick()
        {
            _server.Rewinder.RecordTick(_server.Tick.CurrentTick);
        }

        /// <summary>
        /// Parks the target off the ray for <paramref name="offRayTicks"/> ticks, then steps it onto
        /// the ray for <paramref name="onRayTicks"/>. Returns the first tick recorded with the target
        /// on the ray - any rewind resolving to before it must miss.
        /// </summary>
        private uint ParkOffRayThenStepOn(int offRayTicks, int onRayTicks)
        {
            RegisterTarget();

            MoveTarget(OffRayPosition);
            RunServerTicks(offRayTicks);

            uint onRaySince = _server.Tick.CurrentTick;
            MoveTarget(OnRayPosition);
            RunServerTicks(onRayTicks);

            return onRaySince;
        }

        private static InputBatchMessage BuildInput(uint firstTick, float renderTick, ushort count)
        {
            var msg = new InputBatchMessage
            {
                SubTickOffset = 0f,
                LastSnapshotTick = firstTick,
                HistoryCount = count,
                History = new InputHistoryItem[64]
            };
            for (int i = 0; i < count; i++)
            {
                msg.History[i] = new InputHistoryItem
                {
                    Tick = firstTick + (uint)i,
                    RenderTick = renderTick,
                    // 4 bytes: ProcessPeerInputs treats anything shorter as "no input present".
                    Payload = new ArraySegment<byte>(new byte[4])
                };
            }
            return msg;
        }

        /// <summary>
        /// The core regression: a peer that has never had an input executed must not be handed the
        /// maximum rewind. Before the fix the ring-buffer miss reported render tick 0, which the
        /// clamp lifted to the oldest permitted tick - where the target had not been for 60 ticks.
        /// </summary>
        [Test]
        public void PlayerRaycast_PeerWithNoExecutedInput_DoesNotRewindToOldestPermittedTick()
        {
            AuthenticateClient();
            uint onRaySince = ParkOffRayThenStepOn(offRayTicks: 60, onRayTicks: 4);
            RecordPresentTick();

            var peer = GetTestPeer();
            uint currentTick = _server.Tick.CurrentTick;

            Assert.IsTrue(float.IsNaN(peer.LastKnownRenderTick),
                "Precondition: no input has executed for this peer, so its last known render tick is still unknown.");

            // The tick the discarded ring-buffer miss used to ask for, resolved exactly as the old
            // code resolved it. Asserting the setup puts it before the target stepped onto the ray
            // keeps this test honest - it fails loudly rather than passing vacuously if the rewind
            // bound ever moves.
            float maxRewindTick = _server.ResolveRewindTick(peer, currentTick, 0f);
            Assert.Less(maxRewindTick, (float)onRaySince,
                "Test setup: the maximum permitted rewind must land while the target was still off the ray.");
            Assert.IsFalse(NetShiftPhysics.Raycast(RayOrigin, RayDirection, out _, RayDistance, maxRewindTick),
                "Test setup: a query at the maximum-rewind tick must miss, or this test cannot detect the bug.");

            // The behaviour under test: naming the player must resolve to the present, not the floor.
            bool hit = NetShiftPhysics.Raycast(RayOrigin, RayDirection, out var hitInfo, RayDistance, TestPlayerId);

            Assert.IsTrue(hit,
                "A peer with no executed input must not be granted the maximum rewind: the query resolved to the " +
                "oldest permitted tick (where the target had not stood for 60 ticks) instead of to the present.");
            Assert.AreEqual(TargetEntityId, hitInfo.HitEntityId, "Hit the wrong entity.");
        }

        /// <summary>
        /// The other half of the same guard: reusing the last known render tick must not become
        /// "never rewind". A peer that reported a render tick well inside the leniency window must
        /// still be rewound to it.
        /// </summary>
        [Test]
        public void PlayerRaycast_PeerWithReportedRenderTick_StillRewindsToIt()
        {
            AuthenticateClient();
            uint onRaySince = ParkOffRayThenStepOn(offRayTicks: 60, onRayTicks: 2);

            // Report having drawn 13 ticks ago - inside the 0.4s leniency, so the server must honour
            // it - which is before the target stepped onto the ray.
            uint sendTick = _server.Tick.CurrentTick;
            float reportedRenderTick = sendTick - 13f;
            _client.SendMessage(0, MessageType.Input, BuildInput(sendTick + 1, reportedRenderTick, 10), SendMode.Reliable);
            _client.PlaybackTick();
            RunServerTicks(5);
            RecordPresentTick();

            var peer = GetTestPeer();
            uint currentTick = _server.Tick.CurrentTick;

            Assert.IsFalse(float.IsNaN(peer.LastKnownRenderTick),
                "Precondition: the input should have executed and recorded a render tick.");
            Assert.AreEqual(reportedRenderTick, peer.LastKnownRenderTick, 0.001f,
                "The server should have taken the reported render tick verbatim.");

            float resolved = _server.ResolveRewindTick(peer, currentTick, peer.LastKnownRenderTick);
            Assert.Less(resolved, (float)onRaySince,
                "Test setup: the honoured rewind must land while the target was still off the ray.");

            Assert.IsFalse(NetShiftPhysics.Raycast(RayOrigin, RayDirection, out _, RayDistance, TestPlayerId),
                "A reported render tick inside the leniency window must still produce a real rewind - the query " +
                "resolved to the present instead of to where the client said it was looking.");

            // Proves the miss above is the rewind and not the geometry: the target is on the ray now.
            Assert.IsTrue(NetShiftPhysics.Raycast(RayOrigin, RayDirection, out _, RayDistance, (float)currentTick),
                "Test setup: the target must be on the ray at the present tick.");
        }

        /// <summary>
        /// The production shape of the bug: a peer that had input and then starved. Starved ticks
        /// replay LastKnownInput, so they must replay its render tick too - not the ring buffer's 0.
        /// </summary>
        [Test]
        public void PlayerRaycast_PeerStarvedAfterInput_ReusesLastKnownRenderTick()
        {
            AuthenticateClient();
            uint onRaySince = ParkOffRayThenStepOn(offRayTicks: 60, onRayTicks: 2);

            // One input only, reporting the client drew at the tick it sent - so once the server has
            // played it out there is nothing behind it and the peer starves with a recent, valid
            // render tick as its last known one.
            uint sendTick = _server.Tick.CurrentTick;
            _client.SendMessage(0, MessageType.Input, BuildInput(sendTick + 1, sendTick, 1), SendMode.Reliable);
            _client.PlaybackTick();
            RunServerTicks(8);
            RecordPresentTick();

            var peer = GetTestPeer();
            uint currentTick = _server.Tick.CurrentTick;

            Assert.Greater(peer.ConsecutiveInputMisses, 0,
                "Precondition: the peer should have starved after its single input was played out.");
            Assert.AreEqual((float)sendTick, peer.LastKnownRenderTick, 0.001f,
                "Starving must not overwrite the last known render tick.");

            float maxRewindTick = _server.ResolveRewindTick(peer, currentTick, 0f);
            Assert.Less(maxRewindTick, (float)onRaySince,
                "Test setup: the maximum permitted rewind must land while the target was still off the ray.");

            float resolved = _server.ResolveRewindTick(peer, currentTick, peer.LastKnownRenderTick);
            Assert.GreaterOrEqual(resolved, (float)onRaySince,
                "Test setup: the last known render tick must resolve to a tick where the target was on the ray.");

            bool hit = NetShiftPhysics.Raycast(RayOrigin, RayDirection, out var hitInfo, RayDistance, TestPlayerId);

            Assert.IsTrue(hit,
                "A starved tick must replay the last known render tick, not the ring buffer's 0 - the query was " +
                "rewound to the oldest permitted tick, where the target had not stood for 60 ticks.");
            Assert.AreEqual(TargetEntityId, hitInfo.HitEntityId, "Hit the wrong entity.");
        }
    }
}
