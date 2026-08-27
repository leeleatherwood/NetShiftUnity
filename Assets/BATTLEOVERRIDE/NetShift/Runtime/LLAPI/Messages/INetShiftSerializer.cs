// [NetShift LLAPI]
using BATTLEOVERRIDE.NetShift.LLAPI.Serialization;

namespace BATTLEOVERRIDE.NetShift.LLAPI.Messages
{
    /// <summary>
    /// The message codec seam.
    /// </summary>
    /// <remarks>
    /// Every message type implements <see cref="INetSerializable"/> and writes its own fields. There
    /// is no reflection fallback and no auto-serialization for plain classes: a type that does not
    /// implement the interface fails to compile against these methods rather than failing on the
    /// first packet it is asked to carry.
    /// </remarks>
    public interface INetShiftSerializer
    {
        byte[] Serialize<T>(T obj) where T : INetSerializable;
        void Serialize<T>(NetDataWriter writer, T obj) where T : INetSerializable;
        T Deserialize<T>(byte[] data) where T : INetSerializable, new();
        T Deserialize<T>(global::System.ArraySegment<byte> data) where T : INetSerializable, new();
    }
}
