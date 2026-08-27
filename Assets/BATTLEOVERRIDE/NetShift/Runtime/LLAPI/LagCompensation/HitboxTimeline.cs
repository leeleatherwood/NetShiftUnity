// [NetShift LLAPI]
using UnityEngine;
using BATTLEOVERRIDE.NetShift.LLAPI;
using BATTLEOVERRIDE.NetShift.LLAPI.Core;
using BATTLEOVERRIDE.NetShift.LLAPI.Entities;

namespace BATTLEOVERRIDE.NetShift.LLAPI.LagCompensation
{
    public sealed class HitboxTimeline : MonoBehaviour
    {
        public uint EntityId { get; set; }
        public HitboxPart[] Parts { get; private set; }

        private INetShiftEntity _identity;

        private void Awake()
        {
            Parts = GetComponentsInChildren<HitboxPart>(true);
            // INetShiftEntity is implemented by MonoBehaviour-derived classes, so we can search parent components.
            foreach (var mb in GetComponentsInParent<MonoBehaviour>(true))
            {
                if (mb is INetShiftEntity entity)
                {
                    _identity = entity;
                    break;
                }
            }
        }

        private void Start()
        {
            if (_identity != null)
            {
                EntityId = _identity.NetShiftEntityId;
                if (_identity.Peer is NetShiftServer server && server.Rewinder != null)
                {
                    server.Rewinder.Register(this);
                }
            }
        }

        private void OnDestroy()
        {
            if (_identity != null && _identity.Peer is NetShiftServer server && server.Rewinder != null)
            {
                server.Rewinder.Unregister(this);
            }
        }
    }
}

