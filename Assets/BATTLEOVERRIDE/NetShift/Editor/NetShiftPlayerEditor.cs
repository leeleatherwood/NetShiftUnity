using UnityEditor;
using UnityEngine;
using BATTLEOVERRIDE.NetShift.HLAPI.Core;

namespace BATTLEOVERRIDE.NetShift.Editor
{
    [CustomEditor(typeof(NetShiftPlayer<,>), true)]
    public class NetShiftPlayerEditor : UnityEditor.Editor
    {
        public override void OnInspectorGUI()
        {
            serializedObject.Update();

            // We hide "_predictionMode" and "InterpolateRemoteEntities" because they are technically 
            // required/irrelevant for the Player entity and might confuse end-users.
            
            DrawPropertiesExcluding(serializedObject, "m_Script", "_predictionMode", "InterpolateRemoteEntities");
            
            serializedObject.ApplyModifiedProperties();
        }
    }
}
