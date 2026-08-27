using BATTLEOVERRIDE.NetShift.LLAPI.Prediction;
using UnityEngine;

namespace BATTLEOVERRIDE.NetShiftDemo
{
    public class CameraManager : MonoBehaviour
    {
        public static CameraManager Instance { get; private set; }

        [SerializeField] private float topClamp = 70.0f;
        [SerializeField] private float bottomClamp = -30.0f;
        [SerializeField] private float cameraAngleOverride = 0.0f;
        [SerializeField] private bool lockCameraPosition = false;
        [SerializeField] private Vector2 lookSensitivity = new Vector2(7.5f, 5.0f);
        [SerializeField] private float followHeight = 1.5f;

        private float _cinemachineTargetYaw;
        private float _cinemachineTargetPitch;
        private Transform _targetTransform;
        private GameObject _cameraFollowPoint;

        private const float _threshold = 0.01f;

        private void Awake()
        {
            if (Instance != null && Instance != this)
            {
                Destroy(gameObject);
                return;
            }
            Instance = this;
        }

        public void SetTarget(Transform target)
        {
            _targetTransform = target;
            if (target != null)
            {
                _cinemachineTargetYaw = target.rotation.eulerAngles.y;
                _cinemachineTargetPitch = 0f;

                if (_cameraFollowPoint == null)
                {
                    _cameraFollowPoint = new GameObject("CameraFollowPoint");
                }
                _cameraFollowPoint.transform.SetParent(null);
                _cameraFollowPoint.transform.position = target.position + Vector3.up * followHeight;
                _cameraFollowPoint.transform.rotation = Quaternion.Euler(0, _cinemachineTargetYaw, 0);

                BindCinemachineCamera(_cameraFollowPoint.transform);
            }
        }

        // The follow point used to be driven by NetShiftTemporalAA.SetCameraFollowPoint, removed in
        // 60be411. SetTarget only positions it once, so without this the camera stayed at the spawn
        // point. LateUpdate runs after NetShiftTemporalAA's Update (execution order 1000), so
        // _targetTransform is the already-interpolated render pose and the camera does not jitter.
        private void LateUpdate()
        {
            if (_cameraFollowPoint == null || _targetTransform == null) return;
            _cameraFollowPoint.transform.position = _targetTransform.position + Vector3.up * followHeight;
        }

        private void BindCinemachineCamera(Transform followTarget)
        {
            var cameras = FindObjectsByType<MonoBehaviour>(FindObjectsSortMode.None);
            foreach (var cam in cameras)
            {
                var type = cam.GetType();
                if (type.Name == "CinemachineCamera" || type.Name == "CinemachineVirtualCamera")
                {

                    var followProp = type.GetProperty("Follow");
                    var lookAtProp = type.GetProperty("LookAt");

                    bool followSet = false;
                    if (followProp != null && followProp.CanWrite)
                    {
                        followProp.SetValue(cam, followTarget);
                        followSet = true;
                    }
                    if (lookAtProp != null && lookAtProp.CanWrite)
                    {
                        lookAtProp.SetValue(cam, followTarget);
                    }

                    if (!followSet)
                    {
                        var targetProp = type.GetProperty("Target");
                        if (targetProp != null && targetProp.CanRead && targetProp.CanWrite)
                        {
                            var targetValue = targetProp.GetValue(cam);
                            var targetType = targetValue.GetType();

                            var trackingField = targetType.GetField("TrackingTarget");
                            var lookAtField = targetType.GetField("LookAtTarget");

                            if (trackingField != null) trackingField.SetValue(targetValue, followTarget);
                            if (lookAtField != null) lookAtField.SetValue(targetValue, followTarget);

                            targetProp.SetValue(cam, targetValue);
                        }
                    }

                    Debug.Log($"[CameraManager] Bound Cinemachine to: {followTarget.name}");
                }
            }
        }

        public void ProcessLookInput(Vector2 lookInput, bool isMouse, float deltaTime)
        {
            if (_cameraFollowPoint == null) return;

            if (lookInput.sqrMagnitude >= _threshold && !lockCameraPosition)
            {
                float deltaTimeMultiplier = isMouse ? 1.0f : deltaTime;
                _cinemachineTargetYaw += lookInput.x * deltaTimeMultiplier * lookSensitivity.x;
                _cinemachineTargetPitch += lookInput.y * deltaTimeMultiplier * lookSensitivity.y;
            }

            _cinemachineTargetYaw = ClampAngle(_cinemachineTargetYaw, float.MinValue, float.MaxValue);
            _cinemachineTargetPitch = ClampAngle(_cinemachineTargetPitch, bottomClamp, topClamp);

            _cameraFollowPoint.transform.rotation = Quaternion.Euler(_cinemachineTargetPitch + cameraAngleOverride, _cinemachineTargetYaw, 0.0f);
        }

        public float GetCameraYaw()
        {
            return _cinemachineTargetYaw;
        }

        private static float ClampAngle(float lfAngle, float lfMin, float lfMax)
        {
            if (lfAngle < -360f) lfAngle += 360f;
            if (lfAngle > 360f) lfAngle -= 360f;
            return Mathf.Clamp(lfAngle, lfMin, lfMax);
        }
    }
}
