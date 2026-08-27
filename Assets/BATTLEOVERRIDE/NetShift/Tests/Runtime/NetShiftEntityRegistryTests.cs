using NUnit.Framework;
using BATTLEOVERRIDE.NetShift.LLAPI.Entities;
using UnityEngine;
using System.Linq;

namespace BATTLEOVERRIDE.NetShift.Tests
{
    public class NetShiftEntityRegistryTests
    {
        [Test]
        public void Registry_RegistersAndRetrievesEntity()
        {
            using (var registry = new NetShiftEntityRegistry(0))
            {
                var go = new GameObject();
                var identity = go.AddComponent<NetShiftEntity>();
                
                // Assign a mock ID
                var idField = typeof(NetShiftEntity).GetProperty("NetShiftEntityId");
                idField.SetValue(identity, 100u);

                registry.Register(identity);

                Assert.IsTrue(registry.TryGet(100u, out var retrieved));
                Assert.AreEqual(identity, retrieved);

                registry.Unregister(100u);
                Assert.IsFalse(registry.TryGet(100u, out _));

                GameObject.DestroyImmediate(go);
            }
        }

        [Test]
        public void Registry_ContainsAllEntities()
        {
            using (var registry = new NetShiftEntityRegistry(0))
            {
                var go1 = new GameObject();
                var identity1 = go1.AddComponent<NetShiftEntity>();
                typeof(NetShiftEntity).GetProperty("NetShiftEntityId").SetValue(identity1, 1u);

                var go2 = new GameObject();
                var identity2 = go2.AddComponent<NetShiftEntity>();
                typeof(NetShiftEntity).GetProperty("NetShiftEntityId").SetValue(identity2, 2u);

                registry.Register(identity1);
                registry.Register(identity2);

                var all = registry.All;
                Assert.AreEqual(2, all.Count());
                Assert.Contains(identity1, all.ToList());
                Assert.Contains(identity2, all.ToList());

                GameObject.DestroyImmediate(go1);
                GameObject.DestroyImmediate(go2);
            }
        }
    }
}
