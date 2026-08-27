// [NetShift LLAPI]
using UnityEngine;
using BATTLEOVERRIDE.NetShift.LLAPI.Prediction;
using BATTLEOVERRIDE.NetShift.LLAPI;
using BATTLEOVERRIDE.NetShift.LLAPI.Core;
using BATTLEOVERRIDE.NetShift.LLAPI.Entities;

namespace BATTLEOVERRIDE.NetShift.LLAPI.Prediction
{
    public static class NetShiftPhysicsExtensions
    {
        /// <summary>
        /// Dynamically resolves the active PhysicsScene context based on peer simulation state.
        /// Redirects queries to local/sharded physics scenes, falling back to default global scene.
        /// </summary>
        public static PhysicsScene GetActivePhysicsScene(this NetShiftPeer peer)
        {
            if (peer is NetShiftClient)
            {
                return Physics.defaultPhysicsScene;
            }
            else if (peer is NetShiftServer server)
            {
                if (server.ServerConfig.UseIsolatedPhysicsScene)
                {
                    return server.LocalPhysicsScene;
                }
            }
            return Physics.defaultPhysicsScene;
        }
    }
}
