// [NetShift LLAPI]
using System;
using System.Collections.Generic;
using System.Text;

namespace BATTLEOVERRIDE.NetShift.LLAPI.Core
{
    /// <summary>
    /// One entry of the prefab manifest: the network id a prefab is addressed by on the wire, and
    /// the Unity asset GUID that id was assigned to.
    ///
    /// The GUID and not the asset name, because the manifest is what says "index 7 means THIS
    /// asset" and a name does not identify an asset - two prefabs called Crate in two folders are
    /// one label and two assets. It also means renaming a prefab does not invalidate a client: a
    /// rename changes nothing about what any index means, so refusing a connection over it would be
    /// a false positive.
    /// </summary>
    public readonly struct PrefabManifestEntry : IComparable<PrefabManifestEntry>
    {
        public readonly uint Id;
        public readonly string Guid;

        public PrefabManifestEntry(uint id, string guid)
        {
            Id = id;
            Guid = guid ?? string.Empty;
        }

        /// <summary>
        /// Total order on (Id, Guid) using an ORDINAL string comparison. Ordinal deliberately:
        /// culture-sensitive comparison would order the same manifest differently on a machine
        /// with a different locale, and the whole point of this type is that two builds agree.
        /// </summary>
        public int CompareTo(PrefabManifestEntry other)
        {
            if (Id != other.Id) return Id < other.Id ? -1 : 1;
            return string.CompareOrdinal(Guid, other.Guid);
        }

        public override string ToString() => $"#{Id} ({Guid})";
    }

    /// <summary>
    /// Prefab identity: a network prefab's id is its INDEX IN THE MANIFEST.
    ///
    /// Both peers take every prefab carrying a <c>NetShiftEntity</c>, sort them by asset GUID, and
    /// number them 1, 2, 3... So each side computes the same index from the same content with no
    /// exchange, the wire carries a small number instead of a wide one, and two prefabs sharing an
    /// id is not improbable - it is unrepresentable. There is nothing here to collision-check.
    ///
    /// This has been through three schemes and the differences matter:
    ///
    /// <list type="bullet">
    /// <item><b>Index into a NAME-sorted array.</b> Renaming one prefab renumbered every prefab
    /// sorting after it, so a client built before the rename spawned a DIFFERENT prefab at the
    /// right position with no error anywhere - the least debuggable failure this library can
    /// produce.</item>
    /// <item><b>FNV-1a/32 of the asset GUID.</b> Fixed the rename problem, at the price of four
    /// bytes on every keyframe record, a scan-time collision check, and a build that could REFUSE
    /// to proceed until a developer reissued the GUID of an asset referenced from dozens of
    /// scenes.</item>
    /// <item><b>Index into a GUID-sorted array</b>, which is this. Rename-safe for the same reason
    /// the hash was - the sort key is the GUID, and a Unity asset keeps its GUID across renames and
    /// moves - but 1-2 bytes on the wire instead of 4, and no collision to check for.</item>
    /// </list>
    ///
    /// The objection to an index is that ADDING a prefab shifts every index after it. That is only
    /// a silent failure without a manifest check, and one already gates the connection:
    /// <see cref="ComputeManifestHash"/> is exchanged in <c>AuthMessage.PrefabManifestHash</c> and a
    /// peer whose content differs is refused before it can spawn anything. A client whose prefab
    /// set has moved on has no business connecting whatever the id scheme is. So that hash stops
    /// being a backstop for a hash that might collide and becomes the SOLE authority on content
    /// agreement - which is why it covers the index -> GUID mapping in order, not just the set.
    /// </summary>
    public static class NetShiftPrefabManifest
    {
        /// <summary>
        /// The index assigned to the first prefab in GUID order. 1, not 0, so that the 0 an
        /// unstamped <c>NetShiftEntity</c> carries stays distinguishable from a real prefab -
        /// 0-based indices would make "never scanned" and "the first prefab" the same number, and
        /// the registry would spawn something rather than report an unknown id.
        /// </summary>
        public const uint FirstIndex = 1u;

        /// <summary>FNV-1a 32-bit offset basis, from the FNV specification.</summary>
        public const uint OffsetBasis = 2166136261u;

        /// <summary>FNV-1a 32-bit prime, from the FNV specification.</summary>
        public const uint Prime = 16777619u;

        /// <summary>
        /// One FNV-1a step: xor the byte in, then multiply by the prime.
        ///
        /// FNV and not <c>string.GetHashCode()</c>: that is explicitly documented as unstable
        /// across .NET versions, processes and platforms - it is randomized per process on .NET
        /// Core - so a server and a client could compute different manifest hashes from identical
        /// content and refuse each other. FNV is two published constants over the input bytes and
        /// is reproducible in any language or runtime.
        /// </summary>
        public static uint Step(uint hash, byte value) => (hash ^ value) * Prime;

        /// <summary>
        /// Lower-cases a Unity asset GUID for use as a sort key and a hash input. Unity hands out
        /// lower-case hex today; normalising means an index can never move because some future call
        /// site produced the same GUID in a different case. Null becomes empty.
        /// </summary>
        public static string NormalizeGuid(string assetGuid) =>
            string.IsNullOrEmpty(assetGuid) ? string.Empty : assetGuid.ToLowerInvariant();

        /// <summary>
        /// THE index assignment rule, in one place: normalise the GUIDs, sort them ORDINALLY, and
        /// number them from <see cref="FirstIndex"/>. Every peer that runs this over the same set
        /// of assets gets the same answer, which is what makes an index meaningful without ever
        /// being negotiated.
        ///
        /// It lives here rather than in the editor scanner so the rule can be exercised by a test
        /// with no <c>AssetDatabase</c> in reach - the scanner calls this, it does not reimplement
        /// it. Duplicate GUIDs cannot occur (Unity enforces uniqueness) and are not special-cased.
        /// </summary>
        public static List<PrefabManifestEntry> AssignIndices(IList<string> assetGuids)
        {
            var result = new List<PrefabManifestEntry>(assetGuids?.Count ?? 0);
            if (assetGuids == null || assetGuids.Count == 0) return result;

            var normalized = new string[assetGuids.Count];
            for (int i = 0; i < assetGuids.Count; i++) normalized[i] = NormalizeGuid(assetGuids[i]);
            Array.Sort(normalized, StringComparer.Ordinal);

            for (int i = 0; i < normalized.Length; i++)
            {
                result.Add(new PrefabManifestEntry(FirstIndex + (uint)i, normalized[i]));
            }
            return result;
        }

        /// <summary>
        /// A single number summarising the whole index -> GUID mapping, exchanged in
        /// <c>AuthMessage.PrefabManifestHash</c> so a peer whose prefab content differs is refused
        /// at connect instead of spawning the wrong prefab for the rest of the match.
        ///
        /// Since an id is now a position rather than something derived from the asset, this hash is
        /// the ONLY thing that makes an id mean the same asset on both sides. It therefore has to
        /// cover the ORDERING and not merely the set: two builds holding the same prefabs numbered
        /// differently must not agree. It does, because each entry contributes its id AND its GUID
        /// as one separated record - so moving an asset from index 3 to index 4 pairs two different
        /// GUIDs with those two ids and changes the result.
        ///
        /// Entries are sorted before hashing, so the value depends only on the mapping and not on
        /// the order the database array happens to store it in. It changes if any prefab is added,
        /// removed or renumbered. It does NOT change on a rename, which is correct: a rename moves
        /// no index, so a client that predates it is still compatible.
        ///
        /// Returns 0 for an empty manifest - a peer with no prefab database has nothing to
        /// validate, and callers treat 0 as "no manifest", mirroring how
        /// <c>NetShiftServerConfig.RequiredClientVersion == 0</c> disables the version gate. A
        /// non-empty manifest therefore never returns 0: on the ~1-in-4-billion chance it hashes
        /// there, it reports 1 instead, so a real manifest can never silently disable the check.
        /// </summary>
        public static uint ComputeManifestHash(IList<PrefabManifestEntry> entries)
        {
            if (entries == null || entries.Count == 0) return 0u;

            var sorted = new PrefabManifestEntry[entries.Count];
            for (int i = 0; i < entries.Count; i++) sorted[i] = entries[i];
            Array.Sort(sorted);

            uint hash = OffsetBasis;
            for (int i = 0; i < sorted.Length; i++)
            {
                // All FOUR bytes, little-endian. An id is small today, but hashing a narrower slice
                // of it would be a silent hole the moment a project grew past that width - and the
                // whole gate now rests on this number.
                uint id = sorted[i].Id;
                hash = Step(hash, (byte)(id & 0xFF));
                hash = Step(hash, (byte)((id >> 8) & 0xFF));
                hash = Step(hash, (byte)((id >> 16) & 0xFF));
                hash = Step(hash, (byte)((id >> 24) & 0xFF));

                byte[] bytes = Encoding.UTF8.GetBytes(sorted[i].Guid ?? string.Empty);
                for (int b = 0; b < bytes.Length; b++)
                {
                    hash = Step(hash, bytes[b]);
                }

                // Record separator, so {(1,"ab"),(2,"c")} and {(1,"a"),(2,"bc")} cannot collide by
                // concatenation.
                hash = Step(hash, 0);
            }

            return hash == 0u ? 1u : hash;
        }
    }
}
