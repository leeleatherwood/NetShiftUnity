// [NetShift LLAPI]
using BATTLEOVERRIDE.NetShift.LLAPI.Entities;
using System.Collections.Generic;

namespace BATTLEOVERRIDE.NetShift.LLAPI.Messages
{
    public static class MessagePool<T> where T : class, new()
    {
        private static readonly Stack<T> _pool = new Stack<T>(1000);

        public static T Get()
        {
            if (_pool.Count > 0)
                return _pool.Pop();
            return new T();
        }

        // Cap the pool size at 5000 elements to prevent unbounded memory growth
        // 5000 is generous enough to handle a full input history window for 60+ players
        private const int MAX_POOL_SIZE = 5000;

        public static void Release(T item)
        {
            if (_pool.Count < MAX_POOL_SIZE)
            {
                _pool.Push(item);
            }
        }
    }
}
