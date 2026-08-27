// [NetShift LLAPI]
using BATTLEOVERRIDE;
using System;
using BATTLEOVERRIDE.NetShift.LLAPI;
using UnityEngine;
using BATTLEOVERRIDE.NetShift.LLAPI.Entities;
using BATTLEOVERRIDE.NetShift.LLAPI.Connection;
using BATTLEOVERRIDE.NetShift.LLAPI.Core;
using BATTLEOVERRIDE.NetShift.LLAPI.Diagnostics;

namespace BATTLEOVERRIDE.NetShift.LLAPI.Recording
{

    public sealed class MatchPlayback : MonoBehaviour
    {

        private LoadedRecording recording;
        private NetShiftServer server;
        private PlaybackTransport transport;

        private PlaybackState state = PlaybackState.Idle;
        private float playbackSpeed = 1.0f;
        private float tickAccumulator;
        private bool isSeeking;

        public PlaybackState State => state;

        public bool IsPlaying => state == PlaybackState.Playing;

        public bool IsPaused => state == PlaybackState.Paused;

        public bool IsSeeking => isSeeking;

        public uint CurrentTick => transport?.CurrentTick ?? 0;

        public uint TotalTicks => recording?.TotalTicks ?? 0;

        // There is no stored tick rate in the recording format (it captures packets, not a
        // timeline with a fixed cadence) - playback paces itself against whatever this build's
        // Time.fixedDeltaTime already is, same as the live session the recording was captured
        // from, since a mismatched build would already have failed LoadedRecording.Validate.
        public float CurrentTime => UnityEngine.Time.fixedDeltaTime > 0f
            ? CurrentTick * UnityEngine.Time.fixedDeltaTime : 0f;

        public float TotalTime => UnityEngine.Time.fixedDeltaTime > 0f
            ? TotalTicks * UnityEngine.Time.fixedDeltaTime : 0f;

        public float Progress => TotalTicks > 0 ? (float)CurrentTick / TotalTicks : 0f;

        public float PlaybackSpeed
        {
            get => playbackSpeed;
            set => playbackSpeed = Mathf.Clamp(value, 0.1f, 100f);
        }

        public NetShiftServer Server => server;

        public LoadedRecording Recording => recording;

        public event Action<NetShiftServer> OnServerCreated;

        public event Action OnPlaybackStarted;

        public event Action OnPlaybackPaused;

        public event Action OnPlaybackFinished;

        public event Action OnPlaybackStopped;

        public event Action<uint> OnSeekCompleted;

        public void LoadRecording(LoadedRecording match)
        {
            if (match == null) throw new ArgumentNullException(nameof(match));

            if (state != PlaybackState.Idle)
                Stop();

            recording = match;
            CreatePlaybackServer();
            state = PlaybackState.Loaded;
        }

        public void Play()
        {
            if (state == PlaybackState.Idle)
            {
                LogShift.LogWarning("[MatchPlayback] No recording loaded. Call LoadRecording() first.");
                return;
            }

            state = PlaybackState.Playing;
            tickAccumulator = 0f;
            OnPlaybackStarted?.Invoke();
        }

        public void Pause()
        {
            if (state != PlaybackState.Playing) return;
            state = PlaybackState.Paused;
            OnPlaybackPaused?.Invoke();
        }

        public void Stop()
        {
            if (state == PlaybackState.Idle) return;

            DestroyPlaybackServer();
            state = PlaybackState.Idle;
            // Dispose promptly rather than waiting on the finalizer - it frees a boxed native
            // allocation the GC has no visibility into and therefore no pressure to reclaim soon.
            recording?.Dispose();
            recording = null;
            tickAccumulator = 0f;
            OnPlaybackStopped?.Invoke();
        }

        public void SeekToTick(uint targetTick)
        {
            if (recording == null)
            {
                LogShift.LogWarning("[MatchPlayback] No recording loaded.");
                return;
            }

            targetTick = (uint)Mathf.Min(targetTick, recording.TotalTicks);
            var previousState = state;

            isSeeking = true;

            DestroyPlaybackServer();

            CreatePlaybackServer();

            FastForwardTo(targetTick);

            isSeeking = false;

            state = previousState == PlaybackState.Playing
                ? PlaybackState.Playing
                : PlaybackState.Paused;

            OnSeekCompleted?.Invoke(targetTick);
        }

        public void SeekToTime(float seconds)
        {
            if (recording == null || Time.fixedDeltaTime <= 0f) return;
            uint targetTick = (uint)(seconds / Time.fixedDeltaTime);
            SeekToTick(targetTick);
        }

        private void Update()
        {
            if (state != PlaybackState.Playing || server == null || isSeeking)
                return;

            if (transport.IsFinished)
            {
                state = PlaybackState.Finished;
                OnPlaybackFinished?.Invoke();
                return;
            }

            float tickDelta = Time.fixedDeltaTime > 0f ? Time.fixedDeltaTime : 1f / 60f;
            tickAccumulator += Time.deltaTime * playbackSpeed;

            while (tickAccumulator >= tickDelta && !transport.IsFinished)
            {

                server.PlaybackTick();
                tickAccumulator -= tickDelta;
            }
        }

        private void OnDestroy()
        {
            Stop();
        }

        private void CreatePlaybackServer()
        {

            transport = new PlaybackTransport(recording);

            var config = new NetShiftServerConfig
            {

                TimeoutTicks = int.MaxValue,
            };

            // No stored tick rate to force Time.fixedDeltaTime to any more - see the note on
            // CurrentTime/TotalTime above. Playback runs at whatever this build's current
            // fixedDeltaTime already is.

            var serverGO = new GameObject("[NetShift Playback Server]");
            serverGO.transform.SetParent(transform);
            server = serverGO.AddComponent<NetShiftServer>();



            server.Initialize(transport, config);

            transport.StartServer();
            server.StartServer();

            OnServerCreated?.Invoke(server);
        }

        private void DestroyPlaybackServer()
        {
            if (server != null)
            {
                server.Shutdown();
                Destroy(server.gameObject);
                server = null;
            }

            if (transport != null)
            {
                transport.Dispose();
                transport = null;
            }
        }

        private void FastForwardTo(uint targetTick)
        {
            if (server == null || transport == null) return;

            uint ticksToProcess = targetTick;
            for (uint i = 0; i < ticksToProcess && !transport.IsFinished; i++)
            {
                server.PlaybackTick();
            }
        }
    }

    public enum PlaybackState
    {

        Idle,

        Loaded,

        Playing,

        Paused,

        Finished,
    }
}

