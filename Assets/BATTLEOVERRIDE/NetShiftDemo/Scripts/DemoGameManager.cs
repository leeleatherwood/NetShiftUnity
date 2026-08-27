using BATTLEOVERRIDE.NetShift.LLAPI.Messages.System;
using UnityEngine;
using BATTLEOVERRIDE.NetShift.LLAPI.Core;
using BATTLEOVERRIDE.NetShift.HLAPI.Core;
using BATTLEOVERRIDE.NetShift.LLAPI.Entities;
using BATTLEOVERRIDE.NetShift.HLAPI;
using System.Collections;

namespace BATTLEOVERRIDE.NetShiftDemo
{
    public class DemoGameManager : MonoBehaviour
    {
        [Tooltip("The Character Prefab to spawn for players")]
        public GameObject CharacterPrefab;

        [Tooltip("Where the player should spawn")]
        public Transform SpawnPoint;

        private NetShiftRunner _runner;

        private void Start()
        {
            _runner = FindFirstObjectByType<NetShiftRunner>();
            StartCoroutine(WaitForServer());
        }

        private IEnumerator WaitForServer()
        {
            // Wait for the NetShiftRunner to fully boot up the server
            while (true)
            {
                if (_runner != null && _runner.Server != null && _runner.Server.IsRunning)
                {
                    // Hook into the Server's authentication pipeline
                    _runner.Server.Players.OnPlayerAuthenticated += HandlePlayerAuthenticated;
                    break;
                }
                yield return null;
            }
        }

        private void HandlePlayerAuthenticated(uint connectionId, AuthMessage authMsg)
        {
            Debug.Log($"[GameManager] Player Authenticated (ConnId: {connectionId}). Spawning character!");
            
            Vector3 spawnPos = SpawnPoint != null ? SpawnPoint.position : Vector3.up * 2;
            Quaternion spawnRot = SpawnPoint != null ? SpawnPoint.rotation : Quaternion.identity;

            // All server registration, AOI routing, and observer linking is handled automatically inside Instantiate!
            NetShiftEntity.Instantiate(CharacterPrefab, spawnPos, spawnRot, 0, authMsg.PlayerId);
        }
    }
}
