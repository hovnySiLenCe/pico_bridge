using System;
using UnityEngine;
#if UNITY_ANDROID && !UNITY_EDITOR
using Unity.XR.PICO.TOBSupport;
#endif

namespace PicoBridge.UI
{
    /// <summary>
    /// Records what the wearer sees (surroundings, video and panel) with the headset's own screen
    /// recorder, through the enterprise service (PICO enterprise headsets only). The files go to
    /// Movies/ScreenRecording on the headset. The service call only toggles and says nothing back,
    /// so the state comes from the recorder's broadcasts (ScreenRecordReceiver.java): it is also
    /// right when the recording is started or stopped from the system menu.
    /// </summary>
    public class ScreenRecorder : MonoBehaviour
    {
        public enum RecordState { Idle, Starting, Recording, Stopping, Failed }

        public RecordState State { get; private set; } = RecordState.Idle;

        /// <summary>How long the running recording is, s.</summary>
        public float Seconds => State == RecordState.Recording || State == RecordState.Stopping
            ? Time.unscaledTime - _recordingSince : 0f;

        /// <summary>Asks the system to start or stop recording; null = the headset's service.
        /// Replaced in editor checks.</summary>
        public Action ToggleOverride;

        private const float AnswerTimeoutS = 5f;  // no broadcast by then: nothing happened
        private const float FailedShownS = 3f;
        private const float PollS = 0.1f;

        private float _stateSince;
        private float _recordingSince;

        /// <summary>The Record button: start, or stop the running recording.</summary>
        public void Toggle()
        {
            if (State == RecordState.Starting || State == RecordState.Stopping)
                return;  // the system has not answered yet: a second toggle would undo the first
            SetState(State == RecordState.Recording ? RecordState.Stopping : RecordState.Starting);
            try
            {
                if (ToggleOverride != null)
                    ToggleOverride();
                else
                    ToggleSystemRecorder();
            }
            catch (Exception e)
            {
                Fail(e.Message);
            }
        }

        /// <summary>The system recorder started or ended a recording.</summary>
        public void OnRecorderEvent(bool recording)
        {
            if (recording && State != RecordState.Recording)
                _recordingSince = Time.unscaledTime;
            SetState(recording ? RecordState.Recording : RecordState.Idle);
        }

        private void SetState(RecordState state)
        {
            State = state;
            _stateSince = Time.unscaledTime;
        }

        private void Fail(string why)
        {
            Debug.LogWarning($"[PicoBridge] Screen recording: {why}");
            SetState(RecordState.Failed);
        }

        private void Update()
        {
            PollReceiver();
            float waited = Time.unscaledTime - _stateSince;
            if (State == RecordState.Starting && waited > AnswerTimeoutS)
                Fail("the system recorder did not start");
            else if (State == RecordState.Stopping && waited > AnswerTimeoutS)
                SetState(RecordState.Recording);  // still running: the button can be pressed again
            else if (State == RecordState.Failed && waited > FailedShownS)
                SetState(RecordState.Idle);
        }

#if UNITY_ANDROID && !UNITY_EDITOR
        private AndroidJavaClass _receiver;
        private int _seenEvents;
        private float _nextPoll;
        private bool _bound;

        private void Awake()
        {
            try
            {
                using (var player = new AndroidJavaClass("com.unity3d.player.UnityPlayer"))
                using (var activity = player.GetStatic<AndroidJavaObject>("currentActivity"))
                {
                    _receiver = new AndroidJavaClass("com.picobridge.record.ScreenRecordReceiver");
                    _receiver.CallStatic("register", activity);
                }
            }
            catch (Exception e)
            {
                _receiver = null;
                Debug.LogWarning($"[PicoBridge] Screen recorder state not available: {e.Message}");
            }
        }

        private void OnDestroy()
        {
            _receiver?.Dispose();
        }

        private void PollReceiver()
        {
            if (_receiver == null || Time.unscaledTime < _nextPoll)
                return;
            _nextPoll = Time.unscaledTime + PollS;
            int events = _receiver.GetStatic<int>("events");
            if (events == _seenEvents)
                return;
            _seenEvents = events;
            OnRecorderEvent(_receiver.GetStatic<bool>("recording"));
        }

        private void ToggleSystemRecorder()
        {
            if (_bound)
            {
                PXR_Enterprise.Record();
                return;
            }
            PXR_Enterprise.InitEnterpriseService();
            PXR_Enterprise.BindEnterpriseService(ok =>
            {
                _bound = ok;
                if (State != RecordState.Starting && State != RecordState.Stopping)
                    return;  // answered too late: the button has given up already
                if (ok)
                    PXR_Enterprise.Record();
                else
                    Fail("the enterprise service refused the connection");
            });
        }
#else
        private void PollReceiver() { }

        private void ToggleSystemRecorder() => throw new NotSupportedException("only on the headset");
#endif
    }
}
