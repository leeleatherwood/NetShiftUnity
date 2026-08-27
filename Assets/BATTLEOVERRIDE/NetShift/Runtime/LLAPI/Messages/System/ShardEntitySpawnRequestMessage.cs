// [NetShift LLAPI]
using BATTLEOVERRIDE.NetShift.LLAPI.Serialization;
using BATTLEOVERRIDE.NetShift.LLAPI.Entities;
namespace BATTLEOVERRIDE.NetShift.LLAPI.Messages
{
    public class ShardEntitySpawnRequestMessage : INetSerializable
    {
        // 1024 bytes is the maximum allowed length for string identifiers to prevent buffer overflow attacks.
        public const int MaxStringLength = 1024;
        
        // 1MB is the maximum allowed length for arbitrary spawn payload data.
        public const int MaxSpawnDataLength = 1024 * 1024;

        public string PrefabId;
        public string EntityType;
        public UnityEngine.Vector3 Position;
        public UnityEngine.Quaternion Rotation;
        public byte[] SpawnData;
        public uint RequestedDomainId;

        public void Serialize(NetDataWriter writer)
        {
            byte[] prefabBytes = global::System.Text.Encoding.UTF8.GetBytes(PrefabId ?? "");
            writer.Put(prefabBytes.Length);
            if (prefabBytes.Length > 0)
                writer.Put(prefabBytes, 0, prefabBytes.Length);

            byte[] typeBytes = global::System.Text.Encoding.UTF8.GetBytes(EntityType ?? "");
            writer.Put(typeBytes.Length);
            if (typeBytes.Length > 0)
                writer.Put(typeBytes, 0, typeBytes.Length);

            writer.Put(Position.x);
            writer.Put(Position.y);
            writer.Put(Position.z);
            writer.Put(Rotation.x);
            writer.Put(Rotation.y);
            writer.Put(Rotation.z);
            writer.Put(Rotation.w);

            int spawnDataLen = SpawnData != null ? SpawnData.Length : 0;
            writer.Put(spawnDataLen);
            if (spawnDataLen > 0)
                writer.Put(SpawnData, 0, spawnDataLen);

            writer.Put(RequestedDomainId);
        }

        public void Deserialize(NetDataReader reader)
        {
            int prefabLen = reader.GetInt();
            if (prefabLen <= 0 || prefabLen > MaxStringLength) { PrefabId = ""; }
            else
            {
                byte[] prefabBytes = new byte[prefabLen];
                reader.GetBytes(prefabBytes, prefabLen);
                PrefabId = global::System.Text.Encoding.UTF8.GetString(prefabBytes);
            }

            int typeLen = reader.GetInt();
            if (typeLen <= 0 || typeLen > MaxStringLength) { EntityType = ""; }
            else
            {
                byte[] typeBytes = new byte[typeLen];
                reader.GetBytes(typeBytes, typeLen);
                EntityType = global::System.Text.Encoding.UTF8.GetString(typeBytes);
            }

            Position = new UnityEngine.Vector3(reader.GetFloat(), reader.GetFloat(), reader.GetFloat());
            Rotation = new UnityEngine.Quaternion(reader.GetFloat(), reader.GetFloat(), reader.GetFloat(), reader.GetFloat());

            int spawnDataLen = reader.GetInt();
            if (spawnDataLen > 0 && spawnDataLen <= MaxSpawnDataLength)
            {
                SpawnData = new byte[spawnDataLen];
                reader.GetBytes(SpawnData, spawnDataLen);
            }

            RequestedDomainId = reader.GetUInt();
        }
    }
}
