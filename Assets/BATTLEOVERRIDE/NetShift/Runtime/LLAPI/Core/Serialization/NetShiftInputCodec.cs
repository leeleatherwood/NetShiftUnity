// [NetShift LLAPI]
using System;

namespace BATTLEOVERRIDE.NetShift.LLAPI.Core
{
    public delegate void InputSerializeDelegate<T>(ref NetShiftBitWriter writer, T value);

    public delegate T InputDeserializeDelegate<T>(ref NetShiftBitReader reader);

    /// <summary>
    /// Generated bit-packed codec for one input struct.
    ///
    /// Input structs used to be registered as NetSerializer "nested types", which meant their codec
    /// signature was <c>Action&lt;NetDataWriter, T&gt;</c> and their encoding was the byte-aligned
    /// half of NetShiftCompressionUtils - a second implementation of every codec that had to agree
    /// with the state path byte-for-byte. It did not: the FixedString clamps were a byte over
    /// capacity, the varint reader was unbounded, and the normalized-vector writer spent four bytes
    /// carrying two. Those were found one at a time, over months, and each was a real
    /// wire-compatibility bug.
    ///
    /// Input and state now share one codec, so there is no second implementation to drift. This
    /// registry exists because the message/envelope layer legitimately stays on
    /// NetDataWriter/NetDataReader - it is a growable managed serializer for variable-shaped
    /// messages, which a fixed-capacity bit writer is not - and input structs needed somewhere to
    /// live that is not that registry.
    /// </summary>
    public static class NetShiftInputCodec<T>
    {
        public static InputSerializeDelegate<T> Serialize;
        public static InputDeserializeDelegate<T> Deserialize;

        public static bool IsRegistered => Serialize != null && Deserialize != null;
    }
}
