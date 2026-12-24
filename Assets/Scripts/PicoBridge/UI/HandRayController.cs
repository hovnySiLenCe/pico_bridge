using Unity.XR.PXR;
using UnityEngine;
using UnityEngine.XR;
using UnityEngine.XR.Interaction.Toolkit;

namespace PicoBridge.UI
{
    /// <summary>
    /// Points a tracked hand's ray at the panel: pose and pinch come from the PICO aim state, an
    /// index pinch is the UI press (what the front trigger is for a controller). The ray itself is
    /// a copy of that side's controller ray, so it looks and behaves the same. It shows only while
    /// the hand is tracked and the system says its aim ray is valid, and not while the PC has
    /// switched the hand rays off (the hands are driving the robot arms).
    /// </summary>
    public class HandRayController : XRBaseController
    {
        /// <summary>The aim ray may drop out this long (the pinch itself disturbs it) before the
        /// ray is hidden and a press let go.</summary>
        private const float AimGraceSeconds = 0.15f;

        /// <summary>The PC repeats "off" every 2 s; without it the rays come back after this long.</summary>
        private const float SwitchedOffSeconds = 6f;

        private static float _offUntil = float.NegativeInfinity;

        /// <summary>Whether the hands' rays may work the panel now.</summary>
        public static bool RaysAllowed => Time.unscaledTime >= _offUntil;

        /// <summary>PC -> hand rays on / off (function HandRays).</summary>
        public static void AllowRays(bool allowed)
        {
            _offUntil = allowed ? float.NegativeInfinity : Time.unscaledTime + SwitchedOffSeconds;
        }

        public struct Aim
        {
            public bool valid;
            public Vector3 position;     // in the Camera Offset's space, like the hand models
            public Quaternion rotation;
            public bool pinching;
        }

        private HandType _hand;
        private GameObject _ray;
        private HandJointLocations _joints;
        private HandAimState _aimState;
        private Aim _aim;
        private float _lastValidTime = float.NegativeInfinity;
        private bool _shown;
        private bool _ignorePinch;  // a pinch that was there before the ray came is not a click

        public bool IsLeft => _hand == HandType.HandLeft;

        /// <summary>Where the aim comes from; replaced only by editor checks (no hands there).</summary>
        public System.Func<Aim> AimSource { get; set; }

        /// <summary>Give each controller ray of the rig a hand twin next to it.</summary>
        public static void InstallBesideControllers()
        {
            foreach (var controller in FindObjectsOfType<ActionBasedController>(true))
            {
                if (controller.GetComponent<XRRayInteractor>() == null)
                    continue;
                switch (UiHover.SideOf(controller.transform))
                {
                    case UiHover.Side.Left: Install(controller, HandType.HandLeft, "Left Hand Ray"); break;
                    case UiHover.Side.Right: Install(controller, HandType.HandRight, "Right Hand Ray"); break;
                }
            }
        }

        private static void Install(ActionBasedController source, HandType hand, string name)
        {
            var parent = source.transform.parent;
            if (parent == null || parent.Find(name) != null)
                return;

            var root = new GameObject(name);
            root.layer = source.gameObject.layer;
            root.SetActive(false);  // nothing below wakes up before it is complete
            root.transform.SetParent(parent, false);
            var controller = root.AddComponent<HandRayController>();
            controller._hand = hand;

            var ray = Instantiate(source.gameObject, root.transform, false);
            ray.name = "Ray";
            ray.transform.localPosition = Vector3.zero;
            ray.transform.localRotation = Quaternion.identity;
            // Keep the ray, its line and its sorting group; drop the controller, its model, its
            // signal gate, and the origins the source's interactor made for itself.
            for (int i = ray.transform.childCount - 1; i >= 0; i--)
                DestroyImmediate(ray.transform.GetChild(i).gameObject);
            foreach (var behaviour in ray.GetComponents<MonoBehaviour>())
            {
                if (!(behaviour is XRRayInteractor) && !(behaviour is XRInteractorLineVisual))
                    DestroyImmediate(behaviour);
            }
            var interactor = ray.GetComponent<XRRayInteractor>();
            interactor.xrController = controller;
            interactor.rayOriginTransform = ray.transform;
            interactor.attachTransform = null;
            foreach (var behaviour in ray.GetComponents<Behaviour>())
                behaviour.enabled = true;
            foreach (var line in ray.GetComponents<Renderer>())
                line.enabled = true;  // the source's may be hidden by its signal gate
            ray.SetActive(false);
            controller._ray = ray;
            root.SetActive(true);
        }

        protected override void UpdateTrackingInput(XRControllerState controllerState)
        {
            if (controllerState == null)
                return;

            var aim = AimSource != null ? AimSource() : ReadAim();
            if (aim.valid)
            {
                _aim = aim;
                _lastValidTime = Time.unscaledTime;
            }
            bool shown = RaysAllowed && Time.unscaledTime - _lastValidTime <= AimGraceSeconds;
            if (shown && !_shown)
                _ignorePinch = true;
            _shown = shown;
            if (!shown || !_aim.pinching)
                _ignorePinch = false;
            if (!shown)
                _aim.pinching = false;

            controllerState.inputTrackingState = shown
                ? InputTrackingState.Position | InputTrackingState.Rotation
                : InputTrackingState.None;
            controllerState.isTracked = shown;
            controllerState.position = _aim.position;
            controllerState.rotation = _aim.rotation;
            if (_ray != null && _ray.activeSelf != shown)
                _ray.SetActive(shown);
        }

        protected override void UpdateInput(XRControllerState controllerState)
        {
            if (controllerState == null)
                return;

            controllerState.ResetFrameDependentStates();
            // Only the UI press: the scene has nothing to grab or activate.
            bool press = _aim.pinching && !_ignorePinch;
            controllerState.uiPressInteractionState.SetFrameState(press, press ? 1f : 0f);
        }

        private Aim ReadAim()
        {
            var aim = new Aim { rotation = Quaternion.identity };
            if (!PXR_HandTracking.GetJointLocations(_hand, ref _joints) || _joints.isActive == 0)
                return aim;
            if (!PXR_HandTracking.GetAimState(_hand, ref _aimState))
                return aim;

            aim.valid = (_aimState.aimStatus & HandAimStatus.AimRayValid) != 0;
            aim.position = _aimState.aimRayPose.Position.ToVector3();
            aim.rotation = _aimState.aimRayPose.Orientation.ToQuat();
            aim.pinching = (_aimState.aimStatus & HandAimStatus.AimRayTouched) != 0;
            return aim;
        }
    }
}
