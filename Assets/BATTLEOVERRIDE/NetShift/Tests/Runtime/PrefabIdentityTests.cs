using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.TestTools;
using BATTLEOVERRIDE.NetShift.LLAPI;
using BATTLEOVERRIDE.NetShift.LLAPI.Connection;
using BATTLEOVERRIDE.NetShift.LLAPI.Core;
using BATTLEOVERRIDE.NetShift.LLAPI.Entities;
using BATTLEOVERRIDE.NetShift.LLAPI.Messages;
using BATTLEOVERRIDE.NetShift.LLAPI.Messages.System;
using BATTLEOVERRIDE.NetShift.LLAPI.Transport;
using BATTLEOVERRIDE.NetShift.HLAPI.Core;

namespace BATTLEOVERRIDE.NetShift.Tests
{
    /// <summary>
    /// Prefab identity: a prefab's network id is its index in the GUID-sorted manifest, and the
    /// connect-time manifest hash is what makes that index mean the same asset on both peers.
    ///
    /// What these guard against is one specific failure. Ids were once array indices into a
    /// NAME-sorted list, so renaming any prefab renumbered every prefab after it, and a client
    /// built before the rename spawned the WRONG PREFAB at the right position - no exception, no
    /// warning, nothing in any log tying the symptom to the cause. Sorting by GUID instead of name
    /// removes the rename hazard; the manifest hash removes the add-a-prefab one, by refusing the
    /// stale peer at connect rather than letting it spawn.
    ///
    /// That makes the manifest hash load-bearing in a way it was not when ids were derived from the
    /// asset: an index carries no information about WHICH prefab it is, so the hash is the only
    /// thing standing between two builds and a silent disagreement. Most of what follows is about
    /// that number.
    /// </summary>
    public class PrefabIdentityTests
    {
        // Two GUID-shaped fixtures. Ordinally, "0000...aa" sorts before "0000...bb".
        private const string GuidA = "000000000000000000000000000000aa";
        private const string GuidB = "000000000000000000000000000000bb";
        private const string GuidC = "000000000000000000000000000000cc";

        // ------------------------------------------------------------------
        // Index assignment
        // ------------------------------------------------------------------

        /// <summary>
        /// The rule, stated: sort by asset GUID, number from 1. Both peers run it over their own
        /// content and arrive at the same answer without exchanging anything, which is the whole
        /// reason an index can be an id at all.
        ///
        /// 1 and not 0 is load-bearing. 0 is what a NetShiftEntity created at runtime carries -
        /// anything that is not an instance of a scanned prefab - and if 0 also meant "the first
        /// prefab" the registry would spawn something for it instead of reporting an unknown id.
        /// </summary>
        [Test]
        public void AssignIndices_SortsByGuidAndNumbersFromOne()
        {
            // Deliberately not in sorted order, and one in upper case.
            var manifest = NetShiftPrefabManifest.AssignIndices(new List<string> { GuidC, GuidA.ToUpperInvariant(), GuidB });

            Assert.AreEqual(3, manifest.Count);
            Assert.AreEqual(1u, manifest[0].Id);
            Assert.AreEqual(GuidA, manifest[0].Guid, "the lowest GUID gets the lowest index, whatever order it was handed in");
            Assert.AreEqual(2u, manifest[1].Id);
            Assert.AreEqual(GuidB, manifest[1].Guid);
            Assert.AreEqual(3u, manifest[2].Id);
            Assert.AreEqual(GuidC, manifest[2].Guid);

            Assert.AreEqual(1u, NetShiftPrefabManifest.FirstIndex,
                "0 must stay reserved for an unstamped entity; a 0-based index would make 'never scanned' and 'the first prefab' the same number");
            Assert.AreEqual(0, NetShiftPrefabManifest.AssignIndices(null).Count);
            Assert.AreEqual(0, NetShiftPrefabManifest.AssignIndices(new List<string>()).Count);
        }

        /// <summary>
        /// Case cannot move an index. Unity hands out lower-case hex today; an id that depended on
        /// that staying true would renumber a whole project the day it stopped.
        /// </summary>
        [Test]
        public void AssignIndices_IsUnaffectedByGuidCaseOrInputOrder()
        {
            var lower = NetShiftPrefabManifest.AssignIndices(new List<string> { GuidA, GuidB, GuidC });
            var mixed = NetShiftPrefabManifest.AssignIndices(new List<string>
            {
                GuidB.ToUpperInvariant(), GuidC, GuidA.ToUpperInvariant(),
            });

            Assert.AreEqual(
                NetShiftPrefabManifest.ComputeManifestHash(lower),
                NetShiftPrefabManifest.ComputeManifestHash(mixed),
                "the same assets in a different order, spelled in a different case, are the same manifest");
        }

        /// <summary>
        /// The objection to an index scheme, and the answer to it, in one test.
        ///
        /// Adding a prefab that sorts early DOES renumber every prefab after it - that is exactly
        /// the positional-index hazard the GUID hash was introduced to kill. It is only a silent
        /// failure without a content check. There is one, it gates the connection, and here it is
        /// seeing the change: the two manifests differ, so the older peer is refused at connect
        /// rather than spawning prefab 2 where the server meant prefab 3.
        /// </summary>
        [Test]
        public void AddingAPrefabRenumbersLaterOnes_AndTheManifestHashSaysSo()
        {
            var before = NetShiftPrefabManifest.AssignIndices(new List<string> { GuidB, GuidC });
            var after = NetShiftPrefabManifest.AssignIndices(new List<string> { GuidA, GuidB, GuidC });

            Assert.AreEqual(1u, before[0].Id);
            Assert.AreEqual(GuidB, before[0].Guid);
            Assert.AreEqual(2u, after[1].Id);
            Assert.AreEqual(GuidB, after[1].Guid,
                "GuidB moved from index 1 to index 2 - the renumbering is real, not hypothetical");

            Assert.AreNotEqual(
                NetShiftPrefabManifest.ComputeManifestHash(before),
                NetShiftPrefabManifest.ComputeManifestHash(after),
                "a peer built before the addition would resolve every index after the new prefab to the wrong asset; the connect gate is the only thing that stops it");
        }

        // ------------------------------------------------------------------
        // Manifest hash
        // ------------------------------------------------------------------

        /// <summary>
        /// THE property the index scheme rests on. Two builds holding exactly the same prefabs, in
        /// a different order, must not agree - because index 1 means a different asset in each.
        ///
        /// Note what fails without it: the id SET is identical ({1,2}), the GUID set is identical,
        /// and only the pairing differs. A hash over ids alone, or over GUIDs alone, reports the
        /// same number for both and waves through a peer that will spawn the wrong prefab for every
        /// entity in the match.
        /// </summary>
        [Test]
        public void ComputeManifestHash_DistinguishesTwoBuildsThatNumberTheSamePrefabsDifferently()
        {
            var forward = new List<PrefabManifestEntry>
            {
                new PrefabManifestEntry(1, GuidA),
                new PrefabManifestEntry(2, GuidB),
            };
            var swapped = new List<PrefabManifestEntry>
            {
                new PrefabManifestEntry(1, GuidB),
                new PrefabManifestEntry(2, GuidA),
            };

            Assert.AreNotEqual(
                NetShiftPrefabManifest.ComputeManifestHash(forward),
                NetShiftPrefabManifest.ComputeManifestHash(swapped),
                "the same prefabs numbered differently hashed the same - the manifest covers the SET but not the ORDERING, which is the one thing an index scheme needs it to cover");
        }

        /// <summary>
        /// The manifest identifies prefabs by ASSET, not by name. Two prefabs called Crate in two
        /// folders are one name and two assets; a manifest keyed on names could not tell a build
        /// that numbered them one way from a build that numbered them the other.
        /// </summary>
        [Test]
        public void ComputeManifestHash_TellsApartAssetsThatShareAName()
        {
            // Same names, different assets: what the entries carry has to be the GUID for these to
            // be distinguishable at all.
            var redFirst = new List<PrefabManifestEntry>
            {
                new PrefabManifestEntry(1, "1111111111111111111111111111111a"), // Red/Crate
                new PrefabManifestEntry(2, "1111111111111111111111111111111b"), // Blue/Crate
            };
            var blueFirst = new List<PrefabManifestEntry>
            {
                new PrefabManifestEntry(1, "1111111111111111111111111111111b"),
                new PrefabManifestEntry(2, "1111111111111111111111111111111a"),
            };

            Assert.AreNotEqual(
                NetShiftPrefabManifest.ComputeManifestHash(redFirst),
                NetShiftPrefabManifest.ComputeManifestHash(blueFirst));
        }

        /// <summary>
        /// Pinned, so the number cannot drift with a refactor or a runtime upgrade and silently
        /// start refusing every client; and independent of the order the entries are handed in,
        /// because the database array's order is an input to the id assignment but not to what the
        /// finished mapping MEANS.
        /// </summary>
        [Test]
        public void ComputeManifestHash_IsPinnedAndIndependentOfInputListOrder()
        {
            var forward = new List<PrefabManifestEntry>
            {
                new PrefabManifestEntry(1, "alpha"),
                new PrefabManifestEntry(2, "beta"),
            };
            var reversed = new List<PrefabManifestEntry>
            {
                new PrefabManifestEntry(2, "beta"),
                new PrefabManifestEntry(1, "alpha"),
            };

            Assert.AreEqual(0xB6EA2148u, NetShiftPrefabManifest.ComputeManifestHash(forward));
            Assert.AreEqual(
                NetShiftPrefabManifest.ComputeManifestHash(forward),
                NetShiftPrefabManifest.ComputeManifestHash(reversed),
                "two peers that list the same mapping in a different order agree about every id and must not be refused");
        }

        [Test]
        public void ComputeManifestHash_ChangesWhenAPrefabIsAddedRemovedOrRenumbered()
        {
            var baseline = new List<PrefabManifestEntry>
            {
                new PrefabManifestEntry(1, GuidA),
                new PrefabManifestEntry(2, GuidB),
            };
            uint h = NetShiftPrefabManifest.ComputeManifestHash(baseline);

            Assert.AreNotEqual(h, NetShiftPrefabManifest.ComputeManifestHash(new List<PrefabManifestEntry>
            {
                new PrefabManifestEntry(1, GuidA),
                new PrefabManifestEntry(3, GuidB),
            }), "renumbered prefab - the case that used to spawn the wrong prefab silently");

            Assert.AreNotEqual(h, NetShiftPrefabManifest.ComputeManifestHash(new List<PrefabManifestEntry>
            {
                new PrefabManifestEntry(1, GuidA),
            }), "removed prefab");

            Assert.AreNotEqual(h, NetShiftPrefabManifest.ComputeManifestHash(new List<PrefabManifestEntry>
            {
                new PrefabManifestEntry(1, GuidA),
                new PrefabManifestEntry(2, GuidB),
                new PrefabManifestEntry(3, GuidC),
            }), "added prefab");

            Assert.AreNotEqual(h, NetShiftPrefabManifest.ComputeManifestHash(new List<PrefabManifestEntry>
            {
                new PrefabManifestEntry(1, GuidA),
                new PrefabManifestEntry(2, GuidC),
            }), "one asset swapped for another at the same index");
        }

        /// <summary>
        /// The hash covers ALL FOUR bytes of an id.
        ///
        /// An index is small today, so this looks like it is guarding a case that cannot arise -
        /// which is the point. A hash that quietly only saw the low byte would agree with itself on
        /// every project under 256 prefabs and then start waving mismatched builds through at 257,
        /// with nothing in the failure to point back here.
        /// </summary>
        [Test]
        public void ComputeManifestHash_CoversTheWholeIdNotJustItsLowBytes()
        {
            static uint Hash(uint id) => NetShiftPrefabManifest.ComputeManifestHash(
                new List<PrefabManifestEntry> { new PrefabManifestEntry(id, GuidA) });

            Assert.AreNotEqual(Hash(0x00000001), Hash(0x00000101), "ids differing only above bit 7");
            Assert.AreNotEqual(Hash(0x00000001), Hash(0x00010001), "ids differing only above bit 15");
            Assert.AreNotEqual(Hash(0x0000FFFF), Hash(0xFFFFFFFF),
                "a sign extension or a cast to a narrower type would show up here");
        }

        /// <summary>
        /// Entries are separated when hashed, so a manifest cannot be aliased by moving a character
        /// from one GUID to the next.
        /// </summary>
        [Test]
        public void ComputeManifestHash_SeparatesEntriesSoGuidsCannotAlias()
        {
            var a = new List<PrefabManifestEntry>
            {
                new PrefabManifestEntry(1, "a"),
                new PrefabManifestEntry(1, "bc"),
            };
            var b = new List<PrefabManifestEntry>
            {
                new PrefabManifestEntry(1, "ab"),
                new PrefabManifestEntry(1, "c"),
            };

            Assert.AreNotEqual(NetShiftPrefabManifest.ComputeManifestHash(a), NetShiftPrefabManifest.ComputeManifestHash(b));
        }

        /// <summary>
        /// 0 is the "no prefab database" sentinel the server reads as "nothing to validate", so an
        /// empty manifest must report it and a real manifest must never be able to.
        /// </summary>
        [Test]
        public void ComputeManifestHash_ReservesZeroForTheEmptyManifest()
        {
            Assert.AreEqual(0u, NetShiftPrefabManifest.ComputeManifestHash(null));
            Assert.AreEqual(0u, NetShiftPrefabManifest.ComputeManifestHash(new List<PrefabManifestEntry>()));

            for (uint id = 0; id < 512; id++)
            {
                var entries = new List<PrefabManifestEntry> { new PrefabManifestEntry(id, GuidA + id) };
                Assert.AreNotEqual(0u, NetShiftPrefabManifest.ComputeManifestHash(entries),
                    "a non-empty manifest that reported 0 would silently disable the connect-time check");
            }

            // The top of the range too, not just where an index would plausibly land.
            foreach (uint id in new uint[] { 0x00010000, 0x7FFFFFFF, 0x80000000, 0xFFFFFFFF })
            {
                var entries = new List<PrefabManifestEntry> { new PrefabManifestEntry(id, GuidA) };
                Assert.AreNotEqual(0u, NetShiftPrefabManifest.ComputeManifestHash(entries));
            }
        }

        // ------------------------------------------------------------------
        // Registry: the STAMPED id resolves the prefab, not the array position
        // ------------------------------------------------------------------

        private static GameObject MakePrefab(string name, uint prefabId)
        {
            var go = new GameObject(name);
            go.SetActive(false);
            var entity = go.AddComponent<NetShiftEntity>();
            entity.PrefabId = prefabId;
            return go;
        }

        /// <summary>
        /// A freshly scanned database has slot i holding index i+1, so id and position agree and
        /// nothing distinguishes "resolved through the map" from "indexed the array". This database
        /// is deliberately NOT that: the ids are stamped in the opposite order to the array.
        ///
        /// The stamped id is what goes on the wire, so it is the authority. A registry that indexed
        /// the array with the id would hand back the other prefab here - silently, with the right
        /// component and the wrong asset, which is the exact failure the whole scheme exists to
        /// prevent. This is reachable in practice from a stale .asset or a hand edit.
        /// </summary>
        [Test]
        public void Registry_FollowsTheStampedId_NotThePositionInTheArray()
        {
            var alpha = MakePrefab("Alpha", 2);
            var beta = MakePrefab("Beta", 1);
            var db = ScriptableObject.CreateInstance<NetShiftPrefabDatabase>();
            db.Prefabs = new[] { alpha, beta };   // slot 0 is id 2, slot 1 is id 1

            var registry = new NetShiftPrefabRegistry();
            registry.Initialize(db);

            var spawnedBeta = registry.GetPooled(1);
            Assert.IsNotNull(spawnedBeta);
            StringAssert.StartsWith("Beta", spawnedBeta.gameObject.name,
                "id 1 resolved to slot 1's occupant - the registry is indexing the array instead of following the stamped id");

            var spawnedAlpha = registry.GetPooled(2);
            Assert.IsNotNull(spawnedAlpha);
            StringAssert.StartsWith("Alpha", spawnedAlpha.gameObject.name);

            registry.Clear();
            UnityEngine.Object.DestroyImmediate(spawnedAlpha.gameObject);
            UnityEngine.Object.DestroyImmediate(spawnedBeta.gameObject);
            UnityEngine.Object.DestroyImmediate(alpha);
            UnityEngine.Object.DestroyImmediate(beta);
            UnityEngine.Object.DestroyImmediate(db);
        }

        /// <summary>
        /// 0 and an index past the end are both unknown ids, and the error says what that means
        /// rather than reporting an array bound.
        ///
        /// 0 matters most: it is what every NetShiftEntity created at runtime carries, so a 0-based
        /// index scheme would have made it resolve to the first prefab in the database and spawn
        /// one. It has to miss.
        /// </summary>
        [Test]
        public void Registry_RejectsAnIdItDoesNotKnow()
        {
            var alpha = MakePrefab("Alpha", 1);
            var db = ScriptableObject.CreateInstance<NetShiftPrefabDatabase>();
            db.Prefabs = new[] { alpha };

            var registry = new NetShiftPrefabRegistry();
            registry.Initialize(db);

            LogAssert.Expect(LogType.Error, new Regex("Unknown PrefabId 0.*does not match the server"));
            Assert.IsNull(registry.GetPooled(0),
                "0 is what an unstamped entity carries; resolving it would spawn the first prefab for anything that was never scanned");

            LogAssert.Expect(LogType.Error, new Regex("Unknown PrefabId 2"));
            Assert.IsNull(registry.GetPooled(2), "2 is one past the end of a one-prefab manifest");

            registry.Clear();
            UnityEngine.Object.DestroyImmediate(alpha);
            UnityEngine.Object.DestroyImmediate(db);
        }

        /// <summary>
        /// The manifest a build is judged on is its STAMPED ids paired with the database's GUIDs -
        /// not the slot positions. Hashing positions would describe a mapping the build does not
        /// use, and a database whose order had drifted from its stamped ids would then pass a gate
        /// it should fail.
        ///
        /// The database here is the drifted one from
        /// <see cref="Registry_FollowsTheStampedId_NotThePositionInTheArray"/>: slot 0 holds id 2.
        /// </summary>
        [Test]
        public void BuildManifest_PairsTheStampedIdWithThatSlotsGuid()
        {
            var alpha = MakePrefab("Alpha", 2);
            var beta = MakePrefab("Beta", 1);
            var db = ScriptableObject.CreateInstance<NetShiftPrefabDatabase>();
            db.Prefabs = new[] { alpha, beta };
            db.PrefabGuids = new[] { GuidA, GuidB };

            var manifest = NetShiftPrefabRegistry.BuildManifest(db);

            Assert.AreEqual(2, manifest.Count);
            Assert.AreEqual(2u, manifest[0].Id, "slot 0's prefab is stamped 2, and the stamped id is what goes on the wire");
            Assert.AreEqual(GuidA, manifest[0].Guid);
            Assert.AreEqual(1u, manifest[1].Id);
            Assert.AreEqual(GuidB, manifest[1].Guid);

            // A build that had these the right way round is a DIFFERENT mapping and must hash
            // differently, or the drift above would be invisible to the connect gate.
            Assert.AreNotEqual(
                NetShiftPrefabManifest.ComputeManifestHash(manifest),
                NetShiftPrefabManifest.ComputeManifestHash(new List<PrefabManifestEntry>
                {
                    new PrefabManifestEntry(1, GuidA),
                    new PrefabManifestEntry(2, GuidB),
                }));

            UnityEngine.Object.DestroyImmediate(alpha);
            UnityEngine.Object.DestroyImmediate(beta);
            UnityEngine.Object.DestroyImmediate(db);
        }

        /// <summary>
        /// A database with no GUID array is a stale one and cannot produce an honest hash - every
        /// id would be paired with an empty string, so any two builds with the same prefab COUNT
        /// would agree with each other. It says so, loudly, rather than reporting a number that
        /// looks perfectly fine.
        /// </summary>
        [Test]
        public void BuildManifest_ReportsADatabaseThatCarriesNoGuids()
        {
            var alpha = MakePrefab("Alpha", 1);
            var db = ScriptableObject.CreateInstance<NetShiftPrefabDatabase>();
            db.Prefabs = new[] { alpha };
            db.PrefabGuids = new string[0];

            LogAssert.Expect(LogType.Error, new Regex("0 asset GUIDs for 1 prefabs.*identifies prefabs BY GUID"));
            var manifest = NetShiftPrefabRegistry.BuildManifest(db);

            Assert.AreEqual(1, manifest.Count);
            Assert.AreEqual(string.Empty, manifest[0].Guid);

            UnityEngine.Object.DestroyImmediate(alpha);
            UnityEngine.Object.DestroyImmediate(db);
        }

        /// <summary>
        /// Two prefabs stamped with the same id means the assets were not rescanned after the
        /// prefab set changed - sequential numbering cannot emit one. The second would never be
        /// spawnable, so it is reported rather than silently shadowed.
        /// </summary>
        [Test]
        public void BuildManifest_ReportsADuplicateStampedId()
        {
            var alpha = MakePrefab("Alpha", 1);
            var beta = MakePrefab("Beta", 1);
            var db = ScriptableObject.CreateInstance<NetShiftPrefabDatabase>();
            db.Prefabs = new[] { alpha, beta };
            db.PrefabGuids = new[] { GuidA, GuidB };

            LogAssert.Expect(LogType.Error, new Regex("Duplicate PrefabId 1 on 'Beta'"));
            var manifest = NetShiftPrefabRegistry.BuildManifest(db);

            Assert.AreEqual(2, manifest.Count, "both are still described - the manifest reports what the build HAS, and this build is broken");

            UnityEngine.Object.DestroyImmediate(alpha);
            UnityEngine.Object.DestroyImmediate(beta);
            UnityEngine.Object.DestroyImmediate(db);
        }

        // ------------------------------------------------------------------
        // Connect-time manifest exchange
        // ------------------------------------------------------------------

        [Test]
        public void AuthMessage_RoundTripsThePrefabManifestHash()
        {
            var sent = new AuthMessage
            {
                Role = AuthRole.Client,
                PlayerId = 77,
                SessionToken = Guid.NewGuid(),
                ClientVersion = 1,
                PrefabManifestHash = 0xDEADBEEF,
            };

            var received = NetShiftSerializer.Deserialize<AuthMessage>(NetShiftSerializer.Serialize(sent));

            Assert.AreEqual(sent.PrefabManifestHash, received.PrefabManifestHash);
            // The neighbouring fields, because a field appended at the wrong offset round-trips
            // itself perfectly while corrupting everything after it.
            Assert.AreEqual(sent.ClientVersion, received.ClientVersion);
            Assert.AreEqual(sent.PlayerId, received.PlayerId);
            Assert.AreEqual(sent.SessionToken, received.SessionToken);
        }

        private sealed class ManifestTransport : ITransport
        {
            public bool Active;
            public readonly List<TransportEvent> PolledEvents = new List<TransportEvent>();
            public readonly List<(uint connectionId, byte[] data, SendMode mode)> SentPackets =
                new List<(uint, byte[], SendMode)>();

            public void StartServer() { Active = true; }
            public void ConnectClient() { }
            public void Shutdown() { Active = false; }
            public bool IsActive => Active;
            public void Poll(List<TransportEvent> events) { events.AddRange(PolledEvents); PolledEvents.Clear(); }
            public void SendOwned(uint connectionId, byte[] ownedBuffer, int length, SendMode mode)
            {
                Send(connectionId, new ArraySegment<byte>(ownedBuffer, 0, length), mode);
                System.Buffers.ArrayPool<byte>.Shared.Return(ownedBuffer);
            }
            public void Send(uint connectionId, ArraySegment<byte> data, SendMode mode)
            {
                var copy = new byte[data.Count];
                if (data.Array != null) Buffer.BlockCopy(data.Array, data.Offset, copy, 0, data.Count);
                SentPackets.Add((connectionId, copy, mode));
            }
            public void Broadcast(ArraySegment<byte> data, SendMode mode) { }
            public void Disconnect(uint connectionId) { }
            public float GetRoundTripTime(uint connectionId) => 0f;
            public float GetPacketLoss(uint connectionId) => 0f;
            public AssertedIdentity? GetAssertedIdentity(uint connectionId) => null;
            public void SetConnectionToken(uint connectionId, object token) { }
            public object GetConnectionToken(uint connectionId) => null;
            public string TransportName => "ManifestTransport";
            public void Dispose() { }
        }

        /// <summary>
        /// Reports a fixed manifest hash and nothing else. The server's auth handler only ever reads
        /// ManifestHash off its registry, so the pooling half is irrelevant here.
        /// </summary>
        private sealed class StubPrefabRegistry : INetShiftPrefabRegistry
        {
            public uint Hash;
            public uint ManifestHash => Hash;
            public void Initialize() { }
            public INetShiftEntity GetPooled(uint prefabId) => null;
            public void ReturnPooled(uint prefabId, INetShiftEntity entity) { }
            public void RecreateInPool(uint prefabId) { }
            public void Clear() { }
        }

        private static ArraySegment<byte> BuildAuthDatagram(
            ulong playerId, uint manifestHash, AuthRole role = AuthRole.Client, byte[] mac = null)
        {
            var authMsg = new AuthMessage
            {
                Role = role,
                PlayerId = playerId,
                SessionToken = Guid.NewGuid(),
                ClientVersion = 1,
                PrefabManifestHash = manifestHash,
                Mac = mac,
            };

            byte[] payload = NetShiftSerializer.Serialize(authMsg);
            byte[] datagram = System.Buffers.ArrayPool<byte>.Shared.Rent(MessageHeader.HEADER_SIZE + payload.Length);
            int totalSize = MessageHeader.Write(datagram, 0, MessageType.Auth, 0, 0, 0, new ArraySegment<byte>(payload));
            return new ArraySegment<byte>(datagram, 0, totalSize);
        }

        /// <summary>
        /// Walks every sub-message of every datagram the server sent, because a datagram packs
        /// several sub-messages behind one envelope header and the one being looked for is not
        /// necessarily first.
        /// </summary>
        private static IEnumerable<(MessageType Type, ArraySegment<byte> Payload)> SentSubMessages(ManifestTransport transport)
        {
            var table = new NetShiftCoreNative.WireSubMessage[MessageHeader.MAX_SUBMESSAGES_PER_DATAGRAM];
            foreach (var packet in transport.SentPackets)
            {
                byte[] data = packet.data;
                // One core call per datagram returns the whole table. This used to walk the framing
                // by hand here, which made the test a sixth transcription of the format: it would
                // have kept passing against a writer that changed, because it had been taught the
                // same layout separately.
                int count = MessageHeader.Read(new ArraySegment<byte>(data), table, out _, out _);
                for (int i = 0; i < count; i++)
                {
                    yield return (
                        (MessageType)table[i].MsgType,
                        new ArraySegment<byte>(data, (int)table[i].PayloadOffset, (int)table[i].PayloadLen));
                }
            }
        }

        private static string FindKickReason(ManifestTransport transport)
        {
            foreach (var (type, payload) in SentSubMessages(transport))
            {
                if (type != MessageType.Kicked) continue;
                var msg = NetShiftSerializer.Deserialize<KickMessage>(payload);
                if (msg != null) return msg.Reason;
            }
            return null;
        }

        private sealed class AuthFixture : IDisposable
        {
            public readonly GameObject Go;
            public readonly NetShiftServer Server;
            public readonly ManifestTransport Transport = new ManifestTransport();
            public readonly StubPrefabRegistry Registry = new StubPrefabRegistry();
            public int ReadyCount;

            public AuthFixture(uint serverManifestHash, bool validate = true, string shardSecret = null)
            {
                Go = new GameObject("ManifestServer");
                Server = Go.AddComponent<NetShiftServer>();
                Registry.Hash = serverManifestHash;
                Server.Prefabs = Registry;
                Server.Initialize(Transport, new NetShiftServerConfig
                {
                    HandshakeTimeoutTicks = 100,
                    ValidatePrefabManifest = validate,
                    ShardSecret = shardSecret,
                });
                Server.StartServer();
                Server.OnClientReady += _ => ReadyCount++;

                Transport.PolledEvents.Add(TransportEvent.Connected(1));
                Server.PlaybackTick();
            }

            public PeerConnection Authenticate(uint clientManifestHash)
            {
                Transport.PolledEvents.Add(TransportEvent.DataReceived(1, BuildAuthDatagram(42UL, clientManifestHash)));
                Server.PlaybackTick();
                return Server.Connections.GetByConnectionId(1);
            }

            /// <summary>
            /// The single-use nonce the server issued to this connection on connect. Read off the
            /// wire rather than reached for through the PeerConnection, so the handshake being
            /// exercised is the real one.
            /// </summary>
            public byte[] ReadShardNonce()
            {
                foreach (var (type, payload) in SentSubMessages(Transport))
                {
                    if (type != MessageType.ShardChallenge) continue;
                    return NetShiftSerializer.Deserialize<ShardChallengeMessage>(payload).Nonce;
                }
                return null;
            }

            /// <summary>
            /// Completes a real shard challenge-response: reads the server's nonce, computes a
            /// VALID Mac over it, and authenticates as a shard. The Mac is genuine on purpose - a
            /// shard refused here is refused on its prefab manifest, not because its credentials
            /// were wrong.
            /// </summary>
            public PeerConnection AuthenticateAsShard(uint shardManifestHash, string shardSecret, ulong shardId = 500UL)
            {
                byte[] nonce = ReadShardNonce();
                Assert.IsNotNull(nonce, "the server must issue a ShardChallenge on connect when ShardSecret is configured");

                byte[] mac = ShardAuthUtility.ComputeMac(shardSecret, nonce, shardId);
                Transport.PolledEvents.Add(TransportEvent.DataReceived(
                    1, BuildAuthDatagram(shardId, shardManifestHash, AuthRole.Shard, mac)));
                Server.PlaybackTick();
                return Server.Connections.GetByConnectionId(1);
            }

            public void Dispose()
            {
                Server.Shutdown();
                UnityEngine.Object.DestroyImmediate(Go);
            }
        }

        /// <summary>
        /// The headline behaviour: a stale client is REFUSED, with a reason a player can read,
        /// instead of connecting and spawning the wrong prefab for the rest of the match.
        /// </summary>
        [Test]
        public void HandleAuth_RejectsAClientWhosePrefabManifestDisagrees()
        {
            using (var fixture = new AuthFixture(serverManifestHash: 0xABCD1234))
            {
                var connection = fixture.Authenticate(clientManifestHash: 0x0BADC0DE);

                Assert.IsFalse(connection.HasAuthenticated, "a client that would spawn the wrong prefabs must not reach the game");
                Assert.AreEqual(0, fixture.ReadyCount, "OnClientReady must not fire for a refused client");

                string reason = FindKickReason(fixture.Transport);
                Assert.AreEqual(NetShiftServer.PrefabManifestMismatchReason, reason,
                    "the player has to be told WHY - a bare disconnect is indistinguishable from a network fault");
                StringAssert.Contains("out of date", reason, "the reason must name the likely cause, not just the symptom");
            }
        }

        [Test]
        public void HandleAuth_AcceptsAClientWhosePrefabManifestMatches()
        {
            using (var fixture = new AuthFixture(serverManifestHash: 0xABCD1234))
            {
                var connection = fixture.Authenticate(clientManifestHash: 0xABCD1234);

                Assert.IsTrue(connection.HasAuthenticated);
                Assert.AreEqual(1, fixture.ReadyCount);
                Assert.IsNull(FindKickReason(fixture.Transport));
            }
        }

        /// <summary>
        /// A server with no prefab database cannot spawn a replicated prefab, so there is nothing
        /// for a client to get wrong and the check stays out of the way. Same "0 disables"
        /// convention as RequiredClientVersion. Every existing headless test and harness depends on
        /// this staying true.
        /// </summary>
        [Test]
        public void HandleAuth_SkipsValidationWhenTheServerHasNoPrefabDatabase()
        {
            using (var fixture = new AuthFixture(serverManifestHash: 0u))
            {
                var connection = fixture.Authenticate(clientManifestHash: 0x0BADC0DE);

                Assert.IsTrue(connection.HasAuthenticated);
                Assert.AreEqual(1, fixture.ReadyCount);
            }
        }

        [Test]
        public void HandleAuth_HonoursTheValidatePrefabManifestOptOut()
        {
            using (var fixture = new AuthFixture(serverManifestHash: 0xABCD1234, validate: false))
            {
                var connection = fixture.Authenticate(clientManifestHash: 0x0BADC0DE);

                Assert.IsTrue(connection.HasAuthenticated, "the opt-out exists for deliberately heterogeneous clients");
                Assert.AreEqual(1, fixture.ReadyCount);
            }
        }

        /// <summary>
        /// A client that sends no manifest at all is not a special case: 0 does not match a real
        /// server manifest, so it is refused like any other disagreement. Without this a stale
        /// client could bypass the gate simply by omitting the field.
        /// </summary>
        [Test]
        public void HandleAuth_RejectsAClientThatSendsNoManifestAtAll()
        {
            using (var fixture = new AuthFixture(serverManifestHash: 0xABCD1234))
            {
                var connection = fixture.Authenticate(clientManifestHash: 0u);

                Assert.IsFalse(connection.HasAuthenticated);
                Assert.AreEqual(NetShiftServer.PrefabManifestMismatchReason, FindKickReason(fixture.Transport));
            }
        }

        // ------------------------------------------------------------------
        // Shards are gated on the same manifest
        // ------------------------------------------------------------------

        private const string TestShardSecret = "shard-secret-for-tests";

        /// <summary>
        /// A shard is not exempt. It inherits NetShiftClient's snapshot handlers, so StateReplicator
        /// reads a uint prefab id out of a server snapshot and calls Prefabs.GetPooled with it -
        /// a stale shard spawns the wrong prefab by exactly the mechanism a stale client does.
        ///
        /// The Mac here is VALID, so this proves the refusal is about the prefab manifest and not a
        /// credential failure standing in for one.
        /// </summary>
        [Test]
        public void HandleAuth_RejectsAShardWhosePrefabManifestDisagrees()
        {
            using (var fixture = new AuthFixture(serverManifestHash: 0xABCD1234, shardSecret: TestShardSecret))
            {
                var connection = fixture.AuthenticateAsShard(shardManifestHash: 0x0BADC0DE, shardSecret: TestShardSecret);

                Assert.IsFalse(connection.HasAuthenticated, "a shard that would spawn the wrong prefabs must not take ownership of entities");
                Assert.IsFalse(connection.IsShard);
                Assert.AreEqual(0, fixture.ReadyCount);
            }
        }

        /// <summary>
        /// A shard operator is not a player. "Update or reinstall your game build" is the wrong
        /// instruction for deployed infrastructure and would send them looking in the wrong place.
        /// </summary>
        [Test]
        public void HandleAuth_GivesARefusedShardAnOperatorFacingReason()
        {
            using (var fixture = new AuthFixture(serverManifestHash: 0xABCD1234, shardSecret: TestShardSecret))
            {
                fixture.AuthenticateAsShard(shardManifestHash: 0x0BADC0DE, shardSecret: TestShardSecret);

                string reason = FindKickReason(fixture.Transport);
                Assert.AreEqual(NetShiftServer.ShardPrefabManifestMismatchReason, reason);
                Assert.AreNotEqual(NetShiftServer.PrefabManifestMismatchReason, reason,
                    "the player-facing string must not be what a shard operator is handed");
                StringAssert.Contains("redeploy the shard", reason, "the reason must name the action its reader can actually take");
            }
        }

        [Test]
        public void HandleAuth_AcceptsAShardWhosePrefabManifestMatches()
        {
            using (var fixture = new AuthFixture(serverManifestHash: 0xABCD1234, shardSecret: TestShardSecret))
            {
                var connection = fixture.AuthenticateAsShard(shardManifestHash: 0xABCD1234, shardSecret: TestShardSecret);

                Assert.IsTrue(connection.HasAuthenticated, "a matching shard must still complete the handshake");
                Assert.IsTrue(connection.IsShard);
                Assert.AreEqual(1, fixture.ReadyCount);
                Assert.IsNull(FindKickReason(fixture.Transport));
            }
        }

        /// <summary>
        /// The manifest gate runs ahead of the Mac check, so it must not have become a way past it:
        /// a peer with the right prefab database and the WRONG secret is still refused.
        /// </summary>
        [Test]
        public void HandleAuth_StillRejectsAShardWithAMatchingManifestButBadCredentials()
        {
            using (var fixture = new AuthFixture(serverManifestHash: 0xABCD1234, shardSecret: TestShardSecret))
            {
                var connection = fixture.AuthenticateAsShard(shardManifestHash: 0xABCD1234, shardSecret: "wrong-secret");

                Assert.IsFalse(connection.HasAuthenticated);
                Assert.IsFalse(connection.IsShard);
                Assert.AreEqual("Invalid shard credentials", FindKickReason(fixture.Transport));
            }
        }
    }
}
