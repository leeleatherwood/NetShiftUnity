// [NetShift LLAPI]
using BATTLEOVERRIDE;
using UnityEngine;
using BATTLEOVERRIDE.NetShift.LLAPI.Entities;
using BATTLEOVERRIDE.NetShift.LLAPI.Transport;

namespace BATTLEOVERRIDE.NetShift.LLAPI.Diagnostics
{

    public class NetworkConditionSimulator : MonoBehaviour
    {
        [Header("Simulation Settings")]
        [Tooltip("Enable or disable the simulator entirely.")]
        public bool IsEnabled = true;

        [Tooltip("Apply simulation to incoming packets.")]
        public bool ApplyInbound = true;

        [Tooltip("Apply simulation to outgoing packets.")]
        public bool ApplyOutbound = true;

        [Header("Conditions")]
        [Tooltip("Base latency in milliseconds added to packets.")]
        [Range(0, 2000)]
        public float LatencyMs = 100f;

        [Tooltip("Random variance in milliseconds added/subtracted from LatencyMs.")]
        [Range(0, 1000)]
        public float JitterMs = 0f;

        [Tooltip("Percentage of packets that are dropped and never delivered.")]
        [Range(0f, 100f)]
        public float PacketLossPercent = 0f;

        public ITransport WrapTransport(ITransport innerTransport)
        {
            if (!IsEnabled)
            {
                return innerTransport;
            }

            LogShift.Log($"[NetworkConditionSimulator] Wrapping {innerTransport.TransportName} with Latency={LatencyMs}ms, Loss={PacketLossPercent}%");
            return new NetworkConditionSimulatorTransport(innerTransport, this);
        }
    }
}

