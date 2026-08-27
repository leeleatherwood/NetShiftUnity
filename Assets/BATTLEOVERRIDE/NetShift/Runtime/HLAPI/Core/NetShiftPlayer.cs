using BATTLEOVERRIDE.NetShift.LLAPI.Core;
using BATTLEOVERRIDE.NetShift.LLAPI.Prediction;
using BATTLEOVERRIDE.NetShift.LLAPI.Entities;
using UnityEngine;

namespace BATTLEOVERRIDE.NetShift.HLAPI.Core
{
    /// <summary>
    /// Base class for the NetShift Player architecture. 
    /// This entity represents the persistent Player on the network and acts as the ultimate router for input and possession.
    /// </summary>
    public abstract class NetShiftPlayer<TInput, TState> : NetShiftPredictedBehaviour<TInput, TState>
        where TInput : unmanaged, IInputData
        where TState : unmanaged, IStateData
    {
        public uint PossessedEntityId { get; protected set; }

        /// <summary>
        /// Possesses the given entity, setting it as the target for this controller's routed inputs.
        /// </summary>
        public virtual void Possess(NetShiftEntity target)
        {
            if (target != null)
            {
                PossessedEntityId = target.NetShiftEntityId;
            }
            else
            {
                PossessedEntityId = 0;
            }
        }
        
        protected override void OnEnable()
        {
            base.OnEnable();
            if (Identity != null)
            {
                Identity.OnControlGained += HandleControlGained;
                Identity.OnControlLost += HandleControlLost;
            }
        }
        
        protected override void OnDisable()
        {
            base.OnDisable();
            if (Identity != null)
            {
                Identity.OnControlGained -= HandleControlGained;
                Identity.OnControlLost -= HandleControlLost;
            }
        }

        protected virtual void HandleControlGained()
        {
            // Forces the NetShift LLAPI to strictly route all device input to this PlayerController entity
            if (NetShiftRunner.Instance != null)
            {
                NetShiftRunner.Instance.ControlledEntity = Identity;
            }
        }

        protected virtual void HandleControlLost()
        {
            if (NetShiftRunner.Instance != null && NetShiftRunner.Instance.ControlledEntity == Identity)
            {
                NetShiftRunner.Instance.ControlledEntity = null;
            }
        }
    }
}
