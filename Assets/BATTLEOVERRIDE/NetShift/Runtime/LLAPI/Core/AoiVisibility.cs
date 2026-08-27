// [NetShift LLAPI]
namespace BATTLEOVERRIDE.NetShift.LLAPI.Core
{
    /// <summary>
    /// How an entity id is encoded inside the per-peer visibility arrays the native AOI fills in.
    ///
    /// The native side packs its decisions into the id rather than paying for parallel arrays. Bit
    /// 31 is set when the entity is visible but NOT due a send this tick, and bits 29-30 carry the
    /// rate band - which rung of the distance ladder the entity fell into for this peer. So every
    /// reader of <c>peerVisibleEntities</c> has to mask before it has an entity id, and has to know
    /// that <see cref="EmptySlot"/> - not 0, and not <c>uint.MaxValue</c> - is what a vacated slot
    /// holds.
    ///
    /// This exists as one place because it had already been written twice with different answers.
    /// The broadcaster masked correctly; the HLAPI runner's AOI filter bridge did not mask at all
    /// and tested <c>uint.MaxValue</c> for the empty slot, so it looked up flagged ids that could
    /// never resolve. The visible effect was that a game's <c>AoiFilter</c> callback was silently
    /// never invoked for far-range entities - the exact case where filtering matters most, because
    /// that is where the bandwidth is and where an unfiltered entity is a wallhack.
    ///
    /// <para><b>The band is why the id is 29 bits and not 31.</b> The packer's byte budget defers
    /// the lowest-priority records when a connection saturates, and "priority" is starvation age
    /// normalised by the entity's own send interval - which is a property of its band. Nothing else
    /// carries the distance across the gap between <c>ComputeAoi</c> and
    /// <c>BroadcastSnapshotsFiltered</c>, and a side array would desynchronise the moment an
    /// <c>IAoiLogicFilter</c> reordered the visible set. 29 bits is 536,870,911 ids.</para>
    ///
    /// Mirrors <c>LOD_BIT</c>, <c>BAND_MASK</c> and <c>ENTITY_ID_MASK</c> in
    /// <c>NetShiftCore/src/spatial/aoi.rs</c> and their twins in
    /// <c>NetShiftCore/src/core/broadcaster.rs</c>. Changing it here alone desynchronises the wire,
    /// which is why <c>netshift_get_abi_version</c> was bumped when the band was added: no struct
    /// size moves, so no <c>sizeof</c> guard can see it.
    /// </summary>
    public static class AoiVisibility
    {
        /// <summary>Bit 31: the entity is visible to this peer but is not due a send this tick.</summary>
        public const uint LodBit = 0x80000000;

        /// <summary>Bits 29-30: which rung of the send-rate ladder this entity fell into, 0 = nearest.</summary>
        public const uint BandMask = 0x60000000;

        /// <summary>How far to shift <see cref="BandMask"/> down to read the band as a number.</summary>
        public const int BandShift = 29;

        /// <summary>Everything below the band bits, i.e. the entity id itself.</summary>
        public const uint IdMask = 0x1FFFFFFF;

        /// <summary>What an unused or vacated slot in the visibility array holds.</summary>
        public const uint EmptySlot = 0x1FFFFFFF;

        /// <summary>The entity id carried by a raw visibility entry, with the flags removed.</summary>
        public static uint IdOf(uint raw) => raw & IdMask;

        /// <summary>True when this entry is visible but throttled - not being sent on this tick.</summary>
        public static bool IsFarLod(uint raw) => (raw & LodBit) != 0;

        /// <summary>Which rung of the rate ladder this entry fell into. 0 is the closest.</summary>
        public static uint BandOf(uint raw) => (raw & BandMask) >> BandShift;

        /// <summary>
        /// Decodes one visibility entry. Returns false for a slot that names no entity, which is
        /// the check every caller needs and the one most likely to be written subtly wrong: both 0
        /// and <see cref="EmptySlot"/> mean "nothing here".
        /// </summary>
        public static bool TryGetEntityId(uint raw, out uint entityId, out bool isFarLod)
        {
            entityId = raw & IdMask;
            isFarLod = (raw & LodBit) != 0;
            return entityId != 0 && entityId != EmptySlot;
        }
    }
}
