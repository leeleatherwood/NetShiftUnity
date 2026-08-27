// [NetShift LLAPI]
using BATTLEOVERRIDE.NetShift.LLAPI.Entities;
using BATTLEOVERRIDE.NetShift.LLAPI.Serialization;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;

namespace BATTLEOVERRIDE.NetShift.LLAPI.Messages
{
    public static class NetShiftExtensions
    {
        public static unsafe void Put(this NetDataWriter writer, FixedString32Bytes str)
        {
            writer.Put((ushort)str.Length);
            byte* ptr = str.GetUnsafePtr();
            for (int i = 0; i < str.Length; i++) writer.Put(ptr[i]);
            for (int i = str.Length; i < 30; i++) writer.Put((byte)0);
        }

        public static unsafe FixedString32Bytes GetFixedString32(this NetDataReader reader)
        {
            FixedString32Bytes str = new FixedString32Bytes();
            ushort len = reader.GetUShort();
            if (len > 30) len = 30;
            byte* buffer = stackalloc byte[len];
            for (int i = 0; i < len; i++) buffer[i] = reader.GetByte();
            str.Append(buffer, len);
            for (int i = len; i < 30; i++) reader.GetByte();
            return str;
        }

        public static unsafe void Put(this NetDataWriter writer, FixedString64Bytes str)
        {
            writer.Put((ushort)str.Length);
            byte* ptr = str.GetUnsafePtr();
            for (int i = 0; i < str.Length; i++) writer.Put(ptr[i]);
            for (int i = str.Length; i < 62; i++) writer.Put((byte)0);
        }

        public static unsafe FixedString64Bytes GetFixedString64(this NetDataReader reader)
        {
            FixedString64Bytes str = new FixedString64Bytes();
            ushort len = reader.GetUShort();
            if (len > 62) len = 62;
            byte* buffer = stackalloc byte[len];
            for (int i = 0; i < len; i++) buffer[i] = reader.GetByte();
            str.Append(buffer, len);
            for (int i = len; i < 62; i++) reader.GetByte();
            return str;
        }

        public static unsafe void Put(this NetDataWriter writer, FixedString128Bytes str)
        {
            writer.Put((ushort)str.Length);
            byte* ptr = str.GetUnsafePtr();
            for (int i = 0; i < str.Length; i++) writer.Put(ptr[i]);
            for (int i = str.Length; i < 126; i++) writer.Put((byte)0);
        }

        public static unsafe FixedString128Bytes GetFixedString128(this NetDataReader reader)
        {
            FixedString128Bytes str = new FixedString128Bytes();
            ushort len = reader.GetUShort();
            if (len > 126) len = 126;
            byte* buffer = stackalloc byte[len];
            for (int i = 0; i < len; i++) buffer[i] = reader.GetByte();
            str.Append(buffer, len);
            for (int i = len; i < 126; i++) reader.GetByte();
            return str;
        }
    }
}
