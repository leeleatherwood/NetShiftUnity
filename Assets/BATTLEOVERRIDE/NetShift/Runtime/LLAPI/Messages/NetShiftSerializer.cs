// [NetShift LLAPI]
using System;
using BATTLEOVERRIDE.NetShift.LLAPI.Serialization;

namespace BATTLEOVERRIDE.NetShift.LLAPI.Messages
{
    /// <summary>
    /// The message codec: a thread-static writer/reader pair and a constrained interface call.
    /// </summary>
    /// <remarks>
    /// This used to wrap a reflection-driven auto-serializer lifted from LiteNetLib, which walked a
    /// type's properties and built per-field delegates on first use. It is gone, for three reasons.
    ///
    /// It was an IL2CPP hazard: it reached types through <c>MakeGenericMethod</c>,
    /// <c>MakeGenericType</c> and <c>Activator.CreateInstance</c> on constructed generics, all of
    /// which throw at runtime under AOT for value-type arguments unless that exact instantiation
    /// happened to be generated ahead of time. Nothing in this package has ever produced an IL2CPP
    /// build, so the failure would have surfaced in the first shipped player rather than in CI.
    ///
    /// It was unattributed: an MIT file sitting in an MPL-2.0 tree with no header. See
    /// <c>Assets/BATTLEOVERRIDE/NetShift/THIRD-PARTY-NOTICES.md</c> for what is left of that lift.
    ///
    /// And it was dead weight. Every message in the library already hand-wrote
    /// <see cref="INetSerializable"/>; input and state structs go through generated codecs
    /// (<see cref="BATTLEOVERRIDE.NetShift.LLAPI.Core.NetShiftInputCodec{T}"/> and
    /// <c>NetShiftStateSerializerRegistry</c>), not this class. The only consumer the reflection
    /// engine had left was a static-constructor block here whose whole job was reflecting over its
    /// generic methods to find them.
    ///
    /// Requiring <see cref="INetSerializable"/> at the constraint is what buys all of that back: the
    /// interface calls below are <c>constrained</c>, not virtual, so a struct message
    /// (<c>AuthMessage</c>, <c>ShardChallengeMessage</c>) binds straight to its own method with no
    /// box - where the old <c>obj is INetSerializable</c> type test boxed on every call.
    /// </remarks>
    public sealed class NetShiftMessageSerializer : INetShiftSerializer
    {
        [ThreadStatic]
        private static NetDataWriter _writer;

        [ThreadStatic]
        private static NetDataReader _sharedReader;

        public byte[] Serialize<T>(T obj) where T : INetSerializable
        {
            if (_writer == null) _writer = new NetDataWriter();
            Serialize(_writer, obj);
            return _writer.CopyData();
        }

        public void Serialize<T>(NetDataWriter writer, T obj) where T : INetSerializable
        {
            writer.Reset();
            obj.Serialize(writer);
        }

        public T Deserialize<T>(byte[] data) where T : INetSerializable, new()
        {
            if (_sharedReader == null) _sharedReader = new NetDataReader();
            _sharedReader.SetSource(data);
            return Read<T>(_sharedReader);
        }

        public T Deserialize<T>(global::System.ArraySegment<byte> data) where T : INetSerializable, new()
        {
            if (_sharedReader == null) _sharedReader = new NetDataReader();
            _sharedReader.SetSource(data.Array, data.Offset, data.Offset + data.Count);
            return Read<T>(_sharedReader);
        }

        private static T Read<T>(NetDataReader reader) where T : INetSerializable, new()
        {
            var obj = new T();
            obj.Deserialize(reader);
            return obj;
        }
    }

    public static class NetShiftSerializer
    {
        public static INetShiftSerializer Current { get; set; } = new NetShiftMessageSerializer();

#if UNITY_EDITOR
        [UnityEngine.RuntimeInitializeOnLoadMethod(UnityEngine.RuntimeInitializeLoadType.SubsystemRegistration)]
        private static void ResetStaticSerializer()
        {
            Current = new NetShiftMessageSerializer();
        }
#endif

        public static byte[] Serialize<T>(T obj) where T : INetSerializable => Current.Serialize(obj);
        public static void Serialize<T>(NetDataWriter writer, T obj) where T : INetSerializable => Current.Serialize(writer, obj);
        public static T Deserialize<T>(byte[] data) where T : INetSerializable, new() => Current.Deserialize<T>(data);
        public static T Deserialize<T>(global::System.ArraySegment<byte> data) where T : INetSerializable, new() => Current.Deserialize<T>(data);

        /// <summary>
        /// Registers a generated input struct's bit-packed codec. Separate from the message codec
        /// above because input structs no longer travel through the NetData codec at all - see
        /// <see cref="BATTLEOVERRIDE.NetShift.LLAPI.Core.NetShiftInputCodec{T}"/>.
        /// </summary>
        public static void RegisterInputType<T>(
            BATTLEOVERRIDE.NetShift.LLAPI.Core.InputSerializeDelegate<T> writer,
            BATTLEOVERRIDE.NetShift.LLAPI.Core.InputDeserializeDelegate<T> reader)
        {
            BATTLEOVERRIDE.NetShift.LLAPI.Core.NetShiftInputCodec<T>.Serialize = writer;
            BATTLEOVERRIDE.NetShift.LLAPI.Core.NetShiftInputCodec<T>.Deserialize = reader;
        }
    }
}
