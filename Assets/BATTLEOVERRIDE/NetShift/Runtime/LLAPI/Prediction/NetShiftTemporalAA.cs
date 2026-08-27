// [NetShift LLAPI]
using BATTLEOVERRIDE;
using System;
using BATTLEOVERRIDE.NetShift.LLAPI;
using BATTLEOVERRIDE.NetShift.LLAPI.Core;
using UnityEngine;
using BATTLEOVERRIDE.NetShift.LLAPI.Entities;
using BATTLEOVERRIDE.NetShift.LLAPI.Prediction;

namespace BATTLEOVERRIDE.NetShift.LLAPI.Prediction
{
    /// <summary>
    /// Converts the fixed-rate simulation pose into a render-rate pose by interpolating between the two most
    /// recent fixed samples, and absorbs prediction-error corrections as a decaying visual offset.
    ///
    /// This must be the ONLY interpolator in the rig. Anything that needs a smoothed pose (cameras, weapon
    /// mounts, nameplates) should be parented under renderTransform and read it, not re-derive its own
    /// interpolation from the raw simulation transform: two interpolators sampling different transforms drift
    /// apart and read as jerking.
    ///
    /// Execution order is pinned late so FixedUpdate samples AFTER the network tick (NetShiftPeer.FixedUpdate,
    /// order 0) has moved the character and any rollback/replay has settled. Without this the sample point is
    /// undefined and can differ between the Editor and a build.
    /// </summary>
    [DefaultExecutionOrder(1000)]
    public class NetShiftTemporalAA : MonoBehaviour, ITemporalAA
    {
        [SerializeField]
        private Transform renderTransform;

        [Tooltip("e-folds per second at which a prediction-error offset decays to zero. Higher snaps sooner.")]
        [SerializeField]
        private float errorDecaySpeed = 10f;

        [Tooltip("Corrections larger than this are snapped rather than smoothed, so respawns and teleports do not glide across the map.")]
        [SerializeField]
        private float errorSnapDistance = 5f;

        private Vector3[] positionHistory = new Vector3[2];
        private Quaternion[] rotationHistory = new Quaternion[2];

        private Vector3 _positionErrorOffset;
        private Quaternion _rotationErrorOffset = Quaternion.identity;

        private void OnEnable()
        {
            positionHistory[0] = transform.position;
            positionHistory[1] = transform.position;
            rotationHistory[0] = transform.rotation;
            rotationHistory[1] = transform.rotation;

            _positionErrorOffset = Vector3.zero;
            _rotationErrorOffset = Quaternion.identity;
        }

        private void FixedUpdate()
        {
            positionHistory[1] = positionHistory[0];
            positionHistory[0] = transform.position;
            rotationHistory[1] = rotationHistory[0];
            rotationHistory[0] = transform.rotation;
        }

        /// <summary>
        /// Called by NetShiftPredictionManager after a reconcile, with the delta between where this entity
        /// was predicted to be and where the server says it actually is.
        /// </summary>
        public void ApplyPredictionErrorOffset(Vector3 positionError, Quaternion rotationError)
        {
            // A respawn or teleport is not a misprediction worth hiding; smoothing one produces a slow
            // glide from the old position, which reads far worse than the snap it replaced.
            if (positionError.sqrMagnitude > errorSnapDistance * errorSnapDistance)
            {
                _positionErrorOffset = Vector3.zero;
                _rotationErrorOffset = Quaternion.identity;
                return;
            }

            // The simulation transform has ALREADY been corrected to the server's answer by the time this
            // runs. Carrying the delta as a decaying offset keeps the rendered pose where the player last
            // saw it and eases it onto the authoritative one, instead of snapping on every correction.
            //
            // Composition: render == sim * offset, and the new render should equal the old one, so
            // offset_new = error * offset_old (and additively for position).
            _positionErrorOffset += positionError;
            _rotationErrorOffset = rotationError * _rotationErrorOffset;
        }

        private void Update()
        {
            // Guard restored: the pre-60be411 version null-checked this in every callback. Without
            // it an unconfigured instance throws once per frame rather than degrading quietly.
            if (renderTransform == null) return;

            // Exponential decay is framerate-independent; Lerp by (speed * deltaTime) is not, so the
            // same errorDecaySpeed would settle at different rates at 60 and 144 fps.
            float decay = Mathf.Exp(-errorDecaySpeed * Time.deltaTime);
            _positionErrorOffset *= decay;
            _rotationErrorOffset = Quaternion.Slerp(Quaternion.identity, _rotationErrorOffset, decay);

            float _lerpFactor = (Time.time - Time.fixedTime) / Time.fixedDeltaTime;
            renderTransform.position = Vector3.Lerp(positionHistory[1], positionHistory[0], _lerpFactor) + _positionErrorOffset;
            renderTransform.rotation = Quaternion.Lerp(rotationHistory[1], rotationHistory[0], _lerpFactor) * _rotationErrorOffset;
        }
    }
}
