using BATTLEOVERRIDE.NetShift.LLAPI.Core;
using NUnit.Framework;

namespace BATTLEOVERRIDE.NetShift.Tests
{
    /// <summary>
    /// The per-peer visibility array packs a far-range LOD flag into bit 31 of each entity id.
    /// Reading that word as an id without masking is a silent failure, not a crash: the lookup misses
    /// and whatever the reader wanted to do simply does not happen. It went unnoticed in the HLAPI
    /// AOI filter bridge, where the consequence was that a game's AoiFilter callback was never
    /// invoked for any far-range entity - so a filter written to hide enemies through walls hid them
    /// at close range and revealed them at distance.
    /// </summary>
    public class AoiVisibilityTests
    {
        // The Rust core is the authority on this encoding: LOD_BIT, BAND_MASK and ENTITY_ID_MASK in
        // spatial/aoi.rs and their twins in core/broadcaster.rs. Asserted rather than assumed,
        // because these numbers agreeing is the whole reason the C# side can read the array the
        // native side wrote - and because nothing else can catch a disagreement: no struct size
        // moves when the field widths inside one word change, so every sizeof() guard stays green.
        [Test]
        public void Constants_MatchTheNativeEncoding()
        {
            Assert.AreEqual(0x80000000u, AoiVisibility.LodBit, "LOD bit must match NetShiftCore LOD_BIT.");
            Assert.AreEqual(0x60000000u, AoiVisibility.BandMask, "Band mask must match NetShiftCore BAND_MASK.");
            Assert.AreEqual(29, AoiVisibility.BandShift, "Band shift must match NetShiftCore BAND_SHIFT.");
            Assert.AreEqual(0x1FFFFFFFu, AoiVisibility.IdMask, "Id mask must be everything below the band bits.");
            Assert.AreEqual(AoiVisibility.IdMask, AoiVisibility.EmptySlot,
                "The empty slot is the all-ones id, which is what makes masking a vacated slot yield it back.");
            Assert.AreEqual(0u, AoiVisibility.IdMask & (AoiVisibility.BandMask | AoiVisibility.LodBit),
                "The three fields must partition the word - an overlap would make a band bit read as part of an id.");
            Assert.AreEqual(uint.MaxValue, AoiVisibility.IdMask | AoiVisibility.BandMask | AoiVisibility.LodBit,
                "...and they must cover it, or a bit is being silently dropped.");
        }

        /// <summary>
        /// The band is the distance priority the native truncation sort computes, and it is what the
        /// byte budget orders its deferrals by. It has to survive the round trip through the packed
        /// word, because nothing else carries it between ComputeAoi and BroadcastSnapshotsFiltered.
        /// </summary>
        [Test]
        public void BandOf_ReadsTheRungWithoutDisturbingTheId()
        {
            const uint entityId = 4242u;
            for (uint band = 0; band <= 3; band++)
            {
                uint raw = entityId | (band << AoiVisibility.BandShift);
                Assert.AreEqual(band, AoiVisibility.BandOf(raw), $"band {band} did not survive packing");
                Assert.AreEqual(entityId, AoiVisibility.IdOf(raw), $"band {band} corrupted the entity id");
                Assert.IsFalse(AoiVisibility.IsFarLod(raw), "the band must not set the throttle bit");
            }
        }

        [Test]
        public void IdOf_StripsTheLodFlag()
        {
            const uint entityId = 4242u;

            Assert.AreEqual(entityId, AoiVisibility.IdOf(entityId), "A near-range entry is already the id.");
            Assert.AreEqual(entityId, AoiVisibility.IdOf(entityId | AoiVisibility.LodBit),
                "A far-range entry must decode to the SAME id, or its registry lookup misses.");
        }

        [Test]
        public void IsFarLod_ReportsTheFlag()
        {
            Assert.IsFalse(AoiVisibility.IsFarLod(7u));
            Assert.IsTrue(AoiVisibility.IsFarLod(7u | AoiVisibility.LodBit));
        }

        [Test]
        public void TryGetEntityId_AcceptsBothRangesAndRejectsEmptySlots()
        {
            Assert.IsTrue(AoiVisibility.TryGetEntityId(9u, out uint near, out bool nearFar));
            Assert.AreEqual(9u, near);
            Assert.IsFalse(nearFar);

            Assert.IsTrue(AoiVisibility.TryGetEntityId(9u | AoiVisibility.LodBit, out uint far, out bool farFar));
            Assert.AreEqual(9u, far, "Far-range entities must still resolve to a usable entity id.");
            Assert.IsTrue(farFar);

            Assert.IsFalse(AoiVisibility.TryGetEntityId(0u, out _, out _), "0 names no entity.");
            Assert.IsFalse(AoiVisibility.TryGetEntityId(AoiVisibility.EmptySlot, out _, out _),
                "A vacated slot names no entity.");
            Assert.IsFalse(AoiVisibility.TryGetEntityId(AoiVisibility.EmptySlot | AoiVisibility.LodBit, out _, out _),
                "A vacated slot is still empty with the LOD bit set.");
        }

        /// <summary>
        /// The specific defect, stated as a test: the pre-fix reader compared the raw word against
        /// uint.MaxValue for "empty" and used it unmasked as an id. Both of those are wrong for a
        /// far-range entry, and this pins the difference so the old form cannot come back.
        /// </summary>
        [Test]
        public void RawWord_IsNotAnEntityId_ForFarRangeEntries()
        {
            const uint entityId = 1234u;
            uint raw = entityId | AoiVisibility.LodBit;

            Assert.AreNotEqual(entityId, raw, "Precondition: the raw word differs from the id it carries.");
            Assert.AreNotEqual(uint.MaxValue, raw,
                "A far-range entry is not uint.MaxValue, so testing for that never skips it - it falls " +
                "through and is used unmasked, which is the bug.");
            Assert.AreEqual(entityId, AoiVisibility.IdOf(raw), "Decoding is what makes it usable.");
        }
    }
}
