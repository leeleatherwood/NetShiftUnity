using UnityEditor;
using UnityEngine;
using BATTLEOVERRIDE.NetShift.LLAPI.Entities;
using System.Diagnostics;
using BATTLEOVERRIDE.NetShift.LLAPI.Core;
using BATTLEOVERRIDE.NetShift.HLAPI.Core;

namespace BATTLEOVERRIDE.NetShift.Editor
{
    [InitializeOnLoad]
    public static class NativeHotReloadHelper
    {
        static NativeHotReloadHelper()
        {
            // Auto-unload before script compilation to unlock the file
            AssemblyReloadEvents.beforeAssemblyReload += () =>
            {
                NetShiftCoreNative.UnloadNativeLibrary();
            };

            // Auto-load/unload around playmode
            EditorApplication.playModeStateChanged += (PlayModeStateChange state) =>
            {
                if (state == PlayModeStateChange.ExitingEditMode || state == PlayModeStateChange.EnteredPlayMode)
                {
                    NetShiftCoreNative.LoadNativeLibrary();
                }
                else if (state == PlayModeStateChange.ExitingPlayMode || state == PlayModeStateChange.EnteredEditMode)
                {
                    NetShiftCoreNative.UnloadNativeLibrary();
                }
            };
            
            // Initial state sync after a script recompile
            if (EditorApplication.isPlayingOrWillChangePlaymode)
            {
                NetShiftCoreNative.LoadNativeLibrary();
            }
            else
            {
                NetShiftCoreNative.UnloadNativeLibrary();
            }
        }

        [MenuItem("NetShift/Build Rust Core (Hot Reload)", false, 0)]
        public static void BuildRustCore()
        {
            UnityEngine.Debug.Log("[NetShift] Starting Hot-Reload Build...");

            // 1. Force unload the library to free the Windows file lock
            NetShiftCoreNative.UnloadNativeLibrary();

            // 2. Start the cargo build process in the background
            string projectPath = System.IO.Path.GetFullPath(System.IO.Path.Combine(Application.dataPath, "..", "NetShiftCore"));
            
            ProcessStartInfo psi = new ProcessStartInfo
            {
                FileName = "cargo",
                Arguments = "build --release",
                WorkingDirectory = projectPath,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };

            try
            {
                using (Process process = new Process { StartInfo = psi })
                {
                    System.Text.StringBuilder stdout = new System.Text.StringBuilder();
                    System.Text.StringBuilder stderr = new System.Text.StringBuilder();

                    process.OutputDataReceived += (sender, e) => { if (e.Data != null) stdout.AppendLine(e.Data); };
                    process.ErrorDataReceived += (sender, e) => { if (e.Data != null) stderr.AppendLine(e.Data); };

                    process.Start();
                    process.BeginOutputReadLine();
                    process.BeginErrorReadLine();
                    
                    process.WaitForExit();

                    if (process.ExitCode != 0)
                    {
                        UnityEngine.Debug.LogError($"[NetShift] Rust Build Failed!\n{stderr.ToString()}\n{stdout.ToString()}");
                        return;
                    }

                    UnityEngine.Debug.Log("[NetShift] Rust Build Successful!");
                }

                // 3. Copy the compiled DLL to the Unity Plugins folder
                string sourceDll = System.IO.Path.Combine(projectPath, "target", "release", "netshift_core.dll");
                string destDll = System.IO.Path.Combine(Application.dataPath, "Plugins", "netshift_core.dll");
                
                System.IO.File.Copy(sourceDll, destDll, true);
                UnityEngine.Debug.Log("[NetShift] Copied new DLL to Plugins folder.");

                // 4. Reload the library instantly
                NetShiftCoreNative.LoadNativeLibrary();
                UnityEngine.Debug.Log("[NetShift] Hot-Reload Complete! The new native code is now active.");
            }
            catch (System.Exception ex)
            {
                UnityEngine.Debug.LogError($"[NetShift] Hot-Reload Exception: {ex.Message}");
            }
        }
    }
}
