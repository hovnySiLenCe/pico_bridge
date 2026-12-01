using PicoBridge.Tracking;
using UnityEngine;

namespace PicoBridge.UI
{
    /// <summary>
    /// Keeps a world-space Canvas in front of the headset using head direction as gaze, or (with
    /// FollowHeadGaze off) leaves it fixed in the world, so turning the head looks around it like
    /// at a screen. Fixed mode starts exactly like following (same target, same smoothing) and
    /// stops once head tracking is valid and the app has run a moment, so the panel starts where
    /// the original one does.
    /// </summary>
    [DisallowMultipleComponent]
    [RequireComponent(typeof(Canvas))]
    public class HeadGazeCanvasFollower : MonoBehaviour
    {
        [SerializeField] private Transform head;
        [SerializeField] private bool followHeadGaze = true;
        [SerializeField] private float distance = 1.2f;
        [SerializeField] private float verticalOffset;
        [SerializeField] private float followSpeed = 10f;
        [SerializeField] private bool keepWorldUp = true;

        private Vector3 _baseScale;
        private bool _hasBaseScale;
        private float _scaleFactor = 1f;
        private bool _placed;  // fixed mode: placed in front of the head already
        private float _enabledAt;

        // Fixed mode follows like the original until head tracking is valid and this long has passed.
        private const float FirstPlacementDelayS = 1.0f;

        /// <summary>Follow the head (true) or stay where it is in the world (false). Turning
        /// following off leaves the canvas where it is now.</summary>
        public bool FollowHeadGaze
        {
            get => followHeadGaze;
            set
            {
                if (followHeadGaze && !value)
                    _placed = StartupSettled();
                followHeadGaze = value;
            }
        }

        public float Distance
        {
            get => distance;
            set
            {
                float clamped = Mathf.Max(0.1f, value);
                if (!Mathf.Approximately(clamped, distance) && !followHeadGaze)
                    PlaceInFront();  // fixed: in front again at the new distance, as following would
                distance = clamped;
            }
        }

        /// <summary>Put the canvas straight in front of the head now (also when it is fixed).</summary>
        public void PlaceInFront()
        {
            var headTransform = ResolveHead();
            if (headTransform == null)
                return;
            ComputeTarget(headTransform, out var position, out var rotation);
            transform.SetPositionAndRotation(position, rotation);
            _placed = true;
        }

        /// <summary>Size of the canvas relative to the scene's (1 = as built).</summary>
        public float ScaleFactor
        {
            get => _scaleFactor;
            set
            {
                CaptureBaseScale();
                _scaleFactor = Mathf.Max(0.05f, value);
                transform.localScale = _baseScale * _scaleFactor;
            }
        }

        private void Awake()
        {
            CaptureBaseScale();
        }

        private void OnEnable()
        {
            _enabledAt = Time.realtimeSinceStartup;
        }

        private void CaptureBaseScale()
        {
            if (_hasBaseScale)
                return;
            _baseScale = transform.localScale;
            _hasBaseScale = true;
        }

        private void LateUpdate()
        {
            if (!followHeadGaze)
            {
                if (_placed)
                    return;
                if (StartupSettled())
                {
                    _placed = true;  // stay where following has brought it
                    return;
                }
            }

            var headTransform = ResolveHead();
            if (headTransform == null)
                return;

            ComputeTarget(headTransform, out var targetPosition, out var targetRotation);
            float t = 1f - Mathf.Exp(-Mathf.Max(0.01f, followSpeed) * Time.deltaTime);
            transform.position = Vector3.Lerp(transform.position, targetPosition, t);
            transform.rotation = Quaternion.Slerp(transform.rotation, targetRotation, t);
        }

        /// <summary>Where the canvas goes in front of the head (the original follow target; the
        /// fixed mode places it at the same spot).</summary>
        private void ComputeTarget(Transform headTransform, out Vector3 targetPosition, out Quaternion targetRotation)
        {
            float clampedDistance = Mathf.Max(0.1f, distance);
            targetPosition =
                headTransform.position +
                headTransform.forward * clampedDistance +
                headTransform.up * verticalOffset;
            targetRotation = FacingRotation(headTransform, targetPosition);
        }

        private Quaternion FacingRotation(Transform headTransform, Vector3 position)
        {
            Vector3 forward = position - headTransform.position;
            if (forward.sqrMagnitude < 0.0001f)
                forward = headTransform.forward;

            Vector3 up = keepWorldUp ? Vector3.up : headTransform.up;
            return Quaternion.LookRotation(forward.normalized, up);
        }

        private bool StartupSettled()
        {
            return Time.realtimeSinceStartup - _enabledAt >= FirstPlacementDelayS &&
                   TrackingSignalStatus.HasValidSignal(TrackingSignalKind.Head);
        }

        private Transform ResolveHead()
        {
            if (head != null)
                return head;

            var mainCamera = UnityEngine.Camera.main;
            if (mainCamera == null)
                return null;

            head = mainCamera.transform;
            return head;
        }

        private void OnValidate()
        {
            distance = Mathf.Max(0.1f, distance);
            followSpeed = Mathf.Max(0.01f, followSpeed);
        }
    }
}
