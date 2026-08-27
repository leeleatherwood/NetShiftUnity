// [NetShift Editor]
using System;
using System.Collections.Generic;
using System.Linq;
using UnityEditor;
using UnityEngine;
using BATTLEOVERRIDE.NetShift.LLAPI.Core;
using BATTLEOVERRIDE.NetShift.LLAPI.Recording;

namespace BATTLEOVERRIDE.NetShift.Editor
{
    /// <summary>
    /// Browses a recording captured via <see cref="NetShiftRecorder"/>
    /// (docs/NetShift_Replay_And_Desync_Gate_Plan.md, Phase B).
    ///
    /// <para><b>What this shows today:</b> every captured entry - tick, direction, connection,
    /// channel, payload length - filterable by connection and direction, plus the recorded
    /// state-hash sequence the desync gate compares against. Clicking an entry shows its raw
    /// payload as a hex dump.</para>
    ///
    /// <para><b>What this does not do yet</b> (reported rather than silently left out): it does
    /// not decode a snapshot payload into per-entity fields, and it does not cross-reference a
    /// tick against the Phase 2.2 per-(peer, entity) send-history counters
    /// (<c>netshift_query_policy_counters</c>, <c>FfiPeerInfo.DiscardedOutPtr</c>) to show
    /// deferred/dormant/discarded entities for that tick inline. Both are real, wire::-decodable
    /// or already-queried data - wiring them into this window is follow-up work, not a design gap
    /// this window pretends doesn't exist.</para>
    /// </summary>
    public sealed class RecordingTimelineWindow : EditorWindow
    {
        private LoadedRecording recording;
        private string loadedPath;
        private string loadError;

        private Vector2 entryListScroll;
        private Vector2 hashListScroll;
        private int selectedEntryIndex = -1;

        private bool showInbound = true;
        private bool showOutbound = true;
        private bool showLifecycle = true;
        private bool showStateHash = false;
        private uint connectionFilter;
        private bool filterByConnection;

        // Filtered rows are decoded once in RebuildFilter and cached here - OnGUI repaints many
        // times a second while the window is visible, and GetEntry crosses the FFI boundary and
        // copies a payload each call, so re-decoding every filtered entry on every repaint would
        // scale badly with recording size for no benefit (a loaded recording is immutable).
        private readonly List<(int Index, RecordingEntry Entry)> filteredEntries = new List<(int, RecordingEntry)>();

        [MenuItem("NetShift/Recording Timeline")]
        public static void Open()
        {
            var window = GetWindow<RecordingTimelineWindow>("NetShift Timeline");
            window.minSize = new Vector2(640, 400);
        }

        private void OnDisable()
        {
            recording?.Dispose();
            recording = null;
        }

        private void OnGUI()
        {
            DrawToolbar();

            if (recording == null)
            {
                if (!string.IsNullOrEmpty(loadError))
                    EditorGUILayout.HelpBox(loadError, MessageType.Error);
                else
                    EditorGUILayout.HelpBox("Load a recording (.bin, written by NetShiftRecorder.Dump) to begin.", MessageType.Info);
                return;
            }

            DrawHeader();

            EditorGUILayout.BeginHorizontal();
            DrawEntryList();
            DrawInspector();
            EditorGUILayout.EndHorizontal();
        }

        private void DrawToolbar()
        {
            EditorGUILayout.BeginHorizontal(EditorStyles.toolbar);
            if (GUILayout.Button("Load Recording...", EditorStyles.toolbarButton, GUILayout.Width(130)))
            {
                string path = EditorUtility.OpenFilePanel("Load NetShift Recording", Application.persistentDataPath, "bin");
                if (!string.IsNullOrEmpty(path))
                    LoadRecording(path);
            }
            if (!string.IsNullOrEmpty(loadedPath))
                GUILayout.Label(loadedPath, EditorStyles.toolbarButton);
            GUILayout.FlexibleSpace();
            EditorGUILayout.EndHorizontal();
        }

        private void LoadRecording(string path)
        {
            recording?.Dispose();
            recording = null;
            loadError = null;
            selectedEntryIndex = -1;

            try
            {
                recording = LoadedRecording.Load(path);
                loadedPath = path;
                RebuildFilter();
            }
            catch (Exception e)
            {
                loadError = e.Message;
                loadedPath = null;
            }
        }

        private void DrawHeader()
        {
            EditorGUILayout.Space(4);
            EditorGUILayout.LabelField(
                $"Format v{recording.FormatVersion}  |  ABI v{recording.AbiVersion}  |  " +
                $"Prefab manifest {recording.PrefabManifestHash:X8}  |  {recording.EntryCount} entries  |  " +
                $"{recording.TotalTicks} ticks  |  {recording.PlayerCount} players");

            // Only checks the ABI version against the currently-loaded native library, not the
            // prefab manifest hash - there is no simple public accessor here for "this Editor
            // session's current prefab manifest hash" (NetShiftPrefabScanner computes it, not
            // NetShiftCoreNative), so a mismatched manifest is reported by
            // NetShiftRecorder/LoadedRecording.Validate at actual replay time instead, where both
            // hashes are genuinely in hand. This still catches a stale native DLL or a
            // corrupt/hand-edited header (format version, magic) against the currently loaded one.
            if (NetShiftCoreNative.IsBound && NetShiftCoreNative.netshift_get_abi_version != null)
            {
                int runningAbiVersion = NetShiftCoreNative.netshift_get_abi_version();
                bool validated = recording.Validate(runningAbiVersion, recording.PrefabManifestHash, out string validationError);
                if (!validated)
                    EditorGUILayout.HelpBox($"Header validation failed: {validationError}", MessageType.Warning);
            }

            EditorGUILayout.Space(2);
            EditorGUILayout.BeginHorizontal();
            showInbound = GUILayout.Toggle(showInbound, "Inbound", EditorStyles.toolbarButton);
            showOutbound = GUILayout.Toggle(showOutbound, "Outbound", EditorStyles.toolbarButton);
            showLifecycle = GUILayout.Toggle(showLifecycle, "Connect/Disconnect", EditorStyles.toolbarButton);
            showStateHash = GUILayout.Toggle(showStateHash, "State hashes", EditorStyles.toolbarButton);
            filterByConnection = GUILayout.Toggle(filterByConnection, "Connection:", EditorStyles.toolbarButton, GUILayout.Width(90));
            using (new EditorGUI.DisabledScope(!filterByConnection))
            {
                connectionFilter = (uint)EditorGUILayout.IntField((int)connectionFilter, GUILayout.Width(60));
            }
            if (GUILayout.Button("Apply filter", GUILayout.Width(90)))
                RebuildFilter();
            EditorGUILayout.EndHorizontal();
        }

        private void RebuildFilter()
        {
            filteredEntries.Clear();
            for (int i = 0; i < recording.EntryCount; i++)
            {
                var entry = recording.GetEntry(i);
                if (filterByConnection && entry.ConnectionId != connectionFilter) continue;

                bool include = entry.Direction switch
                {
                    RecordingEntryDirection.Inbound => showInbound,
                    RecordingEntryDirection.Outbound => showOutbound,
                    RecordingEntryDirection.PeerConnected => showLifecycle,
                    RecordingEntryDirection.PeerDisconnected => showLifecycle,
                    RecordingEntryDirection.StateHash => showStateHash,
                    _ => true,
                };
                if (include) filteredEntries.Add((i, entry));
            }
            selectedEntryIndex = -1;
        }

        private void DrawEntryList()
        {
            EditorGUILayout.BeginVertical(GUILayout.Width(position.width * 0.55f));
            EditorGUILayout.LabelField($"Entries ({filteredEntries.Count}/{recording.EntryCount})", EditorStyles.boldLabel);

            entryListScroll = EditorGUILayout.BeginScrollView(entryListScroll);
            for (int row = 0; row < filteredEntries.Count; row++)
            {
                var (entryIndex, entry) = filteredEntries[row];

                var style = entryIndex == selectedEntryIndex
                    ? EditorStyles.helpBox
                    : GUIStyle.none;

                EditorGUILayout.BeginHorizontal(style);
                if (GUILayout.Button(
                        $"tick {entry.Tick,6}  {DirectionLabel(entry.Direction),-11}  conn {entry.ConnectionId,4}  ch {entry.ChannelId}  {entry.Payload.Length,5} B",
                        EditorStyles.label))
                {
                    selectedEntryIndex = entryIndex;
                }
                EditorGUILayout.EndHorizontal();
            }
            EditorGUILayout.EndScrollView();
            EditorGUILayout.EndVertical();
        }

        private static string DirectionLabel(RecordingEntryDirection direction) => direction switch
        {
            RecordingEntryDirection.Inbound => "inbound",
            RecordingEntryDirection.Outbound => "outbound",
            RecordingEntryDirection.StateHash => "state-hash",
            RecordingEntryDirection.PeerConnected => "connected",
            RecordingEntryDirection.PeerDisconnected => "disconnected",
            _ => "?",
        };

        private void DrawInspector()
        {
            EditorGUILayout.BeginVertical();
            EditorGUILayout.LabelField("Inspector", EditorStyles.boldLabel);

            if (selectedEntryIndex < 0)
            {
                EditorGUILayout.HelpBox("Select an entry to inspect its raw bytes.", MessageType.None);
            }
            else
            {
                var entry = recording.GetEntry(selectedEntryIndex);
                EditorGUILayout.LabelField("Tick", entry.Tick.ToString());
                EditorGUILayout.LabelField("Direction", DirectionLabel(entry.Direction));
                EditorGUILayout.LabelField("Connection", entry.ConnectionId.ToString());
                EditorGUILayout.LabelField("Channel", entry.ChannelId.ToString());
                EditorGUILayout.LabelField("Wall clock (us since capture epoch)", entry.WallTimeMicros.ToString());
                EditorGUILayout.LabelField("Payload length", entry.Payload.Length.ToString());

                if (entry.Direction == RecordingEntryDirection.StateHash && entry.Payload.Length == 8)
                {
                    ulong hash = BitConverter.ToUInt64(entry.Payload, 0);
                    EditorGUILayout.LabelField("Hash", hash.ToString("X16"));
                }
                else if (entry.Payload.Length > 0)
                {
                    EditorGUILayout.LabelField("Payload (hex)", EditorStyles.boldLabel);
                    EditorGUILayout.SelectableLabel(HexDump(entry.Payload), EditorStyles.textArea, GUILayout.Height(200));
                }
            }

            EditorGUILayout.Space(8);
            EditorGUILayout.LabelField("Desync gate baseline", EditorStyles.boldLabel);
            var sequence = recording.GetStateHashSequence();
            EditorGUILayout.LabelField($"{sequence.Length} recorded state hash(es)");
            hashListScroll = EditorGUILayout.BeginScrollView(hashListScroll, GUILayout.Height(150));
            foreach (var (tick, hash) in sequence)
                EditorGUILayout.LabelField($"tick {tick,6}   {hash:X16}");
            EditorGUILayout.EndScrollView();

            EditorGUILayout.EndVertical();
        }

        private static string HexDump(byte[] bytes)
        {
            const int bytesPerLine = 16;
            var sb = new System.Text.StringBuilder();
            for (int offset = 0; offset < bytes.Length; offset += bytesPerLine)
            {
                sb.Append(offset.ToString("X6")).Append(": ");
                int lineLen = Math.Min(bytesPerLine, bytes.Length - offset);
                for (int i = 0; i < lineLen; i++)
                    sb.Append(bytes[offset + i].ToString("X2")).Append(' ');
                sb.AppendLine();
            }
            return sb.ToString();
        }
    }
}
