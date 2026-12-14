"""WebRTC video sender for PICO video preview."""

from __future__ import annotations

import asyncio
import contextlib
import ipaddress
import logging
import threading
import time
from dataclasses import dataclass
from fractions import Fraction
from typing import Any, Awaitable, Callable

import av
import numpy as np

from .camera_request import CameraRequest

log = logging.getLogger("pico_bridge.webrtc")

SignalSender = Callable[[str, Any], Awaitable[None]]

# Sane bounds for the bitrate the headset asks for (it scales 8 Mbit/s at 1280x720 by pixel count).
_MIN_REQUEST_BITRATE = 500_000
_MAX_REQUEST_BITRATE = 40_000_000

try:  # Keep unit tests importable before optional runtime deps are installed.
    from aiortc import VideoStreamTrack as _VideoStreamTrackBase
except Exception:  # pragma: no cover - exercised only in environments without aiortc
    _VideoStreamTrackBase = object

class TestPatternTrack(_VideoStreamTrackBase):
    """aiortc-compatible synthetic video track."""

    kind = "video"

    def __init__(self, width: int, height: int, fps: int):
        super().__init__()
        self.width = width
        self.height = height
        self.fps = max(1, fps)
        self._frame_index = 0
        self._time_base = Fraction(1, 90_000)
        self._pts_step = 90_000 // self.fps

    async def recv(self) -> av.VideoFrame:
        await asyncio.sleep(1 / self.fps)
        frame = _make_rgb_test_frame(self.width, self.height, self._frame_index)
        video_frame = av.VideoFrame.from_ndarray(frame, format="rgb24")
        video_frame.pts = self._frame_index * self._pts_step
        video_frame.time_base = self._time_base
        self._frame_index += 1
        return video_frame


@dataclass(frozen=True)
class PushedFrame:
    frame: np.ndarray | None
    seq: int
    pushed_at: float  # time.monotonic() of the push (0.0 before the first)
    received_at: float  # when the pusher got it (e.g. the camera message arrived), else pushed_at


class ExternalVideoFrameSource:
    """Thread-safe latest-frame buffer for user-supplied RGB video. Tracks waiting for a new
    frame (:meth:`add_waiter`) are woken on their event loop by each push."""

    def __init__(self) -> None:
        self._lock = threading.Lock()
        self._frame: np.ndarray | None = None
        self._seq = 0
        self._updated_at = 0.0
        self._received_at = 0.0
        self._waiters: list[tuple[asyncio.AbstractEventLoop, asyncio.Event]] = []

    def push(self, frame: np.ndarray, received_at: float | None = None) -> int:
        """Store ``frame`` as the newest. ``received_at`` (time.monotonic()) is when the caller
        got it, e.g. when the camera message arrived: the sender logs the latency from there."""
        if not isinstance(frame, np.ndarray):
            raise TypeError("video frame must be a numpy.ndarray")
        if frame.dtype != np.uint8:
            raise TypeError("video frame must use dtype uint8")
        if frame.ndim != 3 or frame.shape[2] != 3:
            raise ValueError("video frame must have shape (height, width, 3)")
        if frame.shape[0] <= 0 or frame.shape[1] <= 0:
            raise ValueError("video frame dimensions must be non-zero")
        if not frame.flags.c_contiguous:
            frame = np.ascontiguousarray(frame)
        else:
            frame = frame.copy()

        with self._lock:
            self._seq += 1
            self._frame = frame
            self._updated_at = time.monotonic()
            self._received_at = self._updated_at if received_at is None else float(received_at)
            seq = self._seq
            waiters = list(self._waiters)
        for loop, event in waiters:
            with contextlib.suppress(RuntimeError):  # that loop is closed: its track is gone
                loop.call_soon_threadsafe(event.set)
        return seq

    def latest(self) -> tuple[np.ndarray | None, int, float]:
        pushed = self.latest_frame()
        return pushed.frame, pushed.seq, pushed.pushed_at

    def latest_frame(self) -> PushedFrame:
        with self._lock:
            frame = None if self._frame is None else self._frame.copy()
            return PushedFrame(frame, self._seq, self._updated_at, self._received_at)

    def add_waiter(self, event: asyncio.Event) -> None:
        """Set ``event`` (on the running loop) whenever a frame is pushed."""
        loop = asyncio.get_running_loop()
        with self._lock:
            self._waiters.append((loop, event))

    def remove_waiter(self, event: asyncio.Event) -> None:
        with self._lock:
            self._waiters = [(loop, e) for loop, e in self._waiters if e is not event]


class VideoTiming:
    """Per-frame latency samples of the sender, summarised (and cleared) every report."""

    def __init__(self) -> None:
        self._lock = threading.Lock()
        self._clear()

    def _clear(self) -> None:
        self.stages: dict[str, list[float]] = {"process": [], "wait": [], "convert": [], "encode_send": [], "total": []}
        self.sent = 0
        self.repeated = 0
        self._since = time.monotonic()

    def add(self, stage: str, seconds: float) -> None:
        with self._lock:
            self.stages[stage].append(seconds * 1000.0)

    def count(self, *, repeated: bool) -> None:
        with self._lock:
            self.sent += 1
            self.repeated += int(repeated)

    def summary(self) -> str:
        """'30.0 fps (0 repeated); ms p50/p95: process 18/25, wait ...'; then cleared."""
        with self._lock:
            span = max(1e-6, time.monotonic() - self._since)
            parts = [f"{self.sent / span:.1f} fps ({self.repeated} repeated)"]
            stages = []
            for name, values in self.stages.items():
                if values:
                    p50, p95 = np.percentile(values, [50, 95])
                    stages.append(f"{name} {p50:.0f}/{p95:.0f}")
            if stages:
                parts.append("ms p50/p95: " + ", ".join(stages))
            self._clear()
        return "; ".join(parts)


class ExternalVideoTrack(_VideoStreamTrackBase):
    """aiortc-compatible video track backed by user-pushed RGB frames.

    Each new pushed frame goes to the encoder as soon as it arrives (at most ``fps`` frames a
    second), stamped with the time it was pushed. It used to sleep a fixed 1/fps and then take
    the newest frame: with the conversion and encoding on top every cycle took ~47 ms, so the
    headset got 20 fps from a 30 fps camera, each frame waited up to a cycle, and the RTP
    timestamps (+33 ms a frame) ran ahead of the real spacing (2026-12-09 trace). Without a new
    frame for ``_REPEAT_AFTER_S`` the last one (black before the first) is sent again so the
    stream stays alive.
    """

    kind = "video"
    _NO_FRAME_WARNING_SECONDS = 2.0
    _REPEAT_AFTER_S = 0.5
    _MIN_INTERVAL_FRACTION = 0.8  # of 1/fps: camera jitter must not hold a frame back

    def __init__(self, source: ExternalVideoFrameSource, width: int, height: int, fps: int):
        super().__init__()
        self.source = source
        self.width = width
        self.height = height
        self.fps = max(1, fps)
        self._time_base = Fraction(1, 90_000)
        self._last_missing_warning_at = 0.0
        self._last_seq = -1
        self._last_frame: np.ndarray | None = None
        self._last_pick: float | None = None
        self._last_return: float | None = None
        self._t0: float | None = None
        self._last_pts = -1
        self._total_from: float | None = None
        self._event: asyncio.Event | None = None
        self.timing = VideoTiming()

    async def recv(self) -> av.VideoFrame:
        loop = asyncio.get_running_loop()
        now = time.monotonic()
        if self._last_return is not None:  # aiortc encoded and sent the previous frame meanwhile
            self.timing.add("encode_send", now - self._last_return)
            if self._total_from is not None:  # pusher got it -> on the wire
                self.timing.add("total", now - self._total_from)
        if self._event is None:
            self._event = asyncio.Event()
            self.source.add_waiter(self._event)
        if self._last_pick is not None:
            earliest = self._last_pick + self._MIN_INTERVAL_FRACTION / self.fps
            if earliest > now:
                await asyncio.sleep(earliest - now)
        pushed = await self._next_pushed()
        picked = time.monotonic()
        self._last_pick = picked
        repeated = pushed is None or pushed.seq == self._last_seq or pushed.frame is None
        if pushed is not None and pushed.frame is not None and not repeated:
            self._last_seq = pushed.seq
            self._last_frame = pushed.frame
            self.timing.add("process", max(0.0, pushed.pushed_at - pushed.received_at))
            self.timing.add("wait", max(0.0, picked - pushed.pushed_at))
        frame = self._last_frame
        if frame is None:
            frame = self._black_frame()
            if picked - self._last_missing_warning_at >= self._NO_FRAME_WARNING_SECONDS:
                self._last_missing_warning_at = picked
                log.warning("external video source has no pushed frames yet; sending black frames")
        video_frame = await loop.run_in_executor(None, self._convert, frame)
        converted = time.monotonic()
        self.timing.add("convert", converted - picked)
        stamp = pushed.pushed_at if not repeated else picked
        if self._t0 is None:
            self._t0 = stamp
        pts = max(int(round((stamp - self._t0) * 90_000)), self._last_pts + 1)
        self._last_pts = pts
        video_frame.pts = pts
        video_frame.time_base = self._time_base
        self.timing.count(repeated=repeated)
        self._total_from = None if repeated else pushed.received_at
        self._last_return = time.monotonic()
        return video_frame

    async def _next_pushed(self) -> PushedFrame | None:
        """The newest pushed frame once it is new, or whatever is there after _REPEAT_AFTER_S."""
        assert self._event is not None
        deadline = time.monotonic() + self._REPEAT_AFTER_S
        while True:
            self._event.clear()
            pushed = self.source.latest_frame()
            if pushed.frame is not None and pushed.seq != self._last_seq:
                return pushed
            remaining = deadline - time.monotonic()
            if remaining <= 0.0:
                return pushed
            with contextlib.suppress(asyncio.TimeoutError):
                await asyncio.wait_for(self._event.wait(), remaining)

    def _convert(self, frame: np.ndarray) -> av.VideoFrame:
        video_frame = av.VideoFrame.from_ndarray(frame, format="rgb24")
        return video_frame.reformat(width=self.width, height=self.height, format="yuv420p")

    def stop(self) -> None:
        if self._event is not None:
            self.source.remove_waiter(self._event)
        super().stop()

    def _black_frame(self) -> np.ndarray:
        return np.zeros((self.height, self.width, 3), dtype=np.uint8)


def _make_rgb_test_frame(width: int, height: int, frame_index: int) -> np.ndarray:
    x = np.linspace(0, 255, width, dtype=np.uint16)[None, :]
    y = np.linspace(0, 255, height, dtype=np.uint16)[:, None]
    red_phase = (frame_index * 3) % 255
    green_phase = (frame_index * 5) % 255
    blue_phase = (frame_index * 7) % 255
    frame = np.empty((height, width, 3), dtype=np.uint8)
    frame[..., 0] = ((x + red_phase) % 255).astype(np.uint8)
    frame[..., 1] = ((y + green_phase) % 255).astype(np.uint8)
    frame[..., 2] = ((x // 2 + y // 2 + blue_phase) % 255).astype(np.uint8)
    bar_width = max(1, width // 12)
    start = (frame_index * 9) % width
    end = min(width, start + bar_width)
    frame[:, start:end, :] = np.array([255, 255, 255], dtype=np.uint8)
    return frame


class WebRtcVideoSender:
    """PC-side WebRTC peer that sends a video track to the headset."""

    _DISCONNECTED_GRACE_SECONDS = 6.0
    _REPORT_SECONDS = 5.0  # one log line of frame rate, latency per stage and network stats

    def __init__(
        self,
        send_signal: SignalSender,
        source: str = "test-pattern",
        frame_source: ExternalVideoFrameSource | None = None,
    ):
        self._send_signal = send_signal
        self._source = source
        self._frame_source = frame_source
        self._pc: Any | None = None
        self._track: Any | None = None
        self._running = False
        self._lock = asyncio.Lock()
        self._generation = 0
        self._report_task: asyncio.Task | None = None

    @property
    def is_running(self) -> bool:
        return self._running

    async def start(self, req: CameraRequest) -> None:
        async with self._lock:
            await self._stop_locked()
            if req.codec != "webrtc":
                raise ValueError(f"WebRtcVideoSender requires codec=webrtc, got {req.codec!r}")
            if self._source not in ("test-pattern", "frames"):
                raise ValueError(f"unsupported WebRTC video source: {self._source!r}")

            from aiortc import RTCConfiguration, RTCPeerConnection

            self._generation += 1
            generation = self._generation
            # No STUN server: the headset is on the same LAN, so host candidates are all it needs.
            # aiortc's default (a Google STUN server) held every offer back 5 s waiting for it.
            pc = RTCPeerConnection(RTCConfiguration(iceServers=[]))
            self._pc = pc
            self._running = True

            @pc.on("icecandidate")
            async def on_icecandidate(candidate: Any) -> None:
                if candidate is None:
                    return
                if self._pc is not pc or self._generation != generation:
                    return
                try:
                    await self._send_signal("WebRtcIceCandidate", _candidate_to_json(candidate))
                except Exception:
                    log.exception("failed to send WebRTC ICE candidate")
                    asyncio.create_task(self._stop_if_current(pc, generation))

            @pc.on("connectionstatechange")
            async def on_connectionstatechange() -> None:
                log.info("WebRTC connection state: %s", pc.connectionState)
                if pc.connectionState in ("failed", "closed"):
                    asyncio.create_task(self._stop_if_current(pc, generation))
                elif pc.connectionState == "disconnected":
                    asyncio.create_task(self._stop_if_still_disconnected(pc, generation))

            try:
                track = self._create_track(req)
                self._track = track
                pc.addTrack(track)
                bitrate = _tune_encoding(pc, req.bitrate)
                offer = await pc.createOffer()
                with ice_host_addresses(ice_gather_address(req.local_ip)):  # gathering happens here
                    await pc.setLocalDescription(offer)
                local = pc.localDescription
                await self._send_signal("WebRtcOffer", {"type": local.type, "sdp": local.sdp})
            except Exception:
                await self._stop_locked()
                raise

            ice_on = ice_gather_address(req.local_ip) or "all interfaces"
            if bitrate is None:
                log.info("WebRTC offer sent (%dx%d @%dfps, ICE on %s)", req.width, req.height, req.fps, ice_on)
            else:
                log.info("WebRTC offer sent (%dx%d @%dfps, %.1f Mbit/s, H.264 preferred, ICE on %s)",
                         req.width, req.height, req.fps, bitrate / 1e6, ice_on)
            self._report_task = asyncio.create_task(self._report_loop(pc, generation, track))

    async def _report_loop(self, pc: Any, generation: int, track: Any) -> None:
        """Every _REPORT_SECONDS: frames sent, the sender's latency per stage (p50/p95) and the
        headset's receiver reports (round trip, jitter, loss)."""
        previous: tuple[float, int] | None = None
        while True:
            await asyncio.sleep(self._REPORT_SECONDS)
            if self._pc is not pc or self._generation != generation:
                return
            parts = []
            timing = getattr(track, "timing", None)
            if timing is not None:
                parts.append(timing.summary())
            try:
                report = await pc.getStats()
            except Exception as exc:  # noqa: BLE001 -- statistics only
                log.debug("WebRTC getStats failed: %s", exc)
                report = None
            network, previous = network_summary(report, previous, time.monotonic())
            parts.append(network)
            log.info("WebRTC video: %s", "; ".join(parts))

    def _create_track(self, req: CameraRequest) -> Any:
        if self._source == "frames":
            if self._frame_source is None:
                raise RuntimeError("frames video source requires an ExternalVideoFrameSource")
            return ExternalVideoTrack(self._frame_source, req.width, req.height, req.fps)
        return TestPatternTrack(req.width, req.height, req.fps)

    async def handle_answer(self, value: Any) -> None:
        async with self._lock:
            if self._pc is None:
                log.warning("WebRtcAnswer ignored; no active peer")
                return
            from aiortc import RTCSessionDescription

            desc = _session_description_from_value(value)
            try:
                await self._pc.setRemoteDescription(RTCSessionDescription(sdp=desc["sdp"], type=desc["type"]))
            except Exception:
                await self._stop_locked()
                raise
            log.info("WebRTC answer applied (codec %s)", answered_video_codec(desc["sdp"]) or "unknown")

    async def handle_ice_candidate(self, value: Any) -> None:
        async with self._lock:
            if self._pc is None:
                log.warning("WebRtcIceCandidate ignored; no active peer")
                return
            try:
                candidate = _candidate_from_value(value)
                await self._pc.addIceCandidate(candidate)
            except Exception as exc:
                log.warning("WebRtcIceCandidate ignored: %s", exc)

    async def stop(self) -> None:
        async with self._lock:
            self._generation += 1
            await self._stop_locked()

    async def _stop_if_current(self, pc: Any, generation: int) -> None:
        async with self._lock:
            if self._pc is not pc or self._generation != generation:
                return
            self._generation += 1
            await self._stop_locked()

    async def _stop_if_still_disconnected(self, pc: Any, generation: int) -> None:
        await asyncio.sleep(self._DISCONNECTED_GRACE_SECONDS)
        async with self._lock:
            if self._pc is not pc or self._generation != generation:
                return
            if pc.connectionState != "disconnected":
                return
            self._generation += 1
            await self._stop_locked()

    async def _stop_locked(self) -> None:
        if self._report_task is not None:
            self._report_task.cancel()
            self._report_task = None
        pc = self._pc
        track = self._track
        self._pc = None
        self._track = None
        self._running = False
        if track is not None:
            try:
                track.stop()
            except Exception as exc:  # pragma: no cover - defensive around native media tracks
                log.debug("Ignoring WebRTC track stop error: %s", exc)
        if pc is not None:
            try:
                await pc.close()
            except Exception as exc:  # pragma: no cover - defensive around native aiortc internals
                log.debug("Ignoring WebRTC peer close error: %s", exc)
            log.info("WebRTC sender stopped")


def network_summary(
    report: Any, previous: tuple[float, int] | None, now: float
) -> tuple[str, tuple[float, int] | None]:
    """'8.3 Mbit/s, headset: RTT 6 ms, jitter 2 ms, lost 0 (0.0 %)' from aiortc's stats report,
    and the (time, bytes sent) for the next call's bitrate."""
    sent_bytes = None
    remote = None
    for stats in (report or {}).values():
        kind = getattr(stats, "type", "")
        if kind == "outbound-rtp" and getattr(stats, "kind", "video") == "video":
            sent_bytes = int(stats.bytesSent)
        elif kind == "remote-inbound-rtp" and getattr(stats, "kind", "video") == "video":
            remote = stats
    parts = []
    current = None
    if sent_bytes is not None:
        current = (now, sent_bytes)
        if previous is not None and now > previous[0] and sent_bytes >= previous[1]:
            parts.append(f"{(sent_bytes - previous[1]) * 8 / (now - previous[0]) / 1e6:.1f} Mbit/s")
    if remote is None:
        parts.append("no receiver report from the headset yet")
    else:
        rtt = getattr(remote, "roundTripTime", None)
        rtt_text = "n/a" if rtt is None else f"{rtt * 1000:.0f} ms"
        jitter_ms = float(remote.jitter) / 90.0  # RTP units of the 90 kHz video clock
        lost = int(remote.packetsLost)
        received = int(getattr(remote, "packetsReceived", 0) or 0)
        share = 100.0 * lost / max(1, lost + received)
        parts.append(f"headset: RTT {rtt_text}, jitter {jitter_ms:.0f} ms, lost {lost} ({share:.1f} %)")
    return ", ".join(parts), current


def ice_gather_address(local_ip: str | None) -> str | None:
    """The one address to gather ICE host candidates on: the PC's end of the headset's TCP
    connection, or None (all interfaces) when that is unknown, loopback (adb reverse) or a
    wildcard."""
    if not local_ip:
        return None
    try:
        address = ipaddress.ip_address(local_ip.split("%", 1)[0])
    except ValueError:
        return None
    if address.is_loopback or address.is_unspecified:
        return None
    if isinstance(address, ipaddress.IPv6Address) and address.ipv4_mapped is not None:
        return str(address.ipv4_mapped)
    return str(address)


@contextlib.contextmanager
def ice_host_addresses(address: str | None):
    """While active, aioice gathers host candidates on ``address`` only (None: unchanged).

    By default aioice binds a socket on every interface (wired, Wi-Fi, docker, VPN) and the
    pair that wins may be on an address that goes away: on 2026-12-08 the media ran over the
    PC's Wi-Fi, the Wi-Fi roamed and got a new DHCP address, every packet then failed with
    "Network is unreachable" and the consent checks closed the video 30 s later. The headset's
    TCP control connection already reaches this PC on a known-good address, so the video uses
    that one too. aioice has no option for this, so its address lookup is swapped for the
    duration of the gathering (one peer at a time, under the sender's lock).
    """
    if address is None:
        yield
        return
    from aioice import ice

    original = ice.get_host_addresses
    ice.get_host_addresses = lambda use_ipv4, use_ipv6: [address]
    try:
        yield
    finally:
        ice.get_host_addresses = original


def _tune_encoding(pc: Any, bitrate: int) -> int | None:
    """Pin the bitrate and prefer H.264; a failure only costs picture quality, never the video."""
    try:
        pinned = pin_encoder_bitrate(bitrate)
        prefer_h264(pc)
        return pinned
    except Exception as exc:  # noqa: BLE001
        log.warning("WebRTC encoder tuning skipped (aiortc defaults apply): %s", exc)
        return None


def pin_encoder_bitrate(bitrate: int) -> int:
    """Make aiortc's video encoders run at the requested bitrate; returns the bitrate used.

    Left alone they ignore the request: they start at their DEFAULT_BITRATE and follow the
    receiver's REMB estimate clamped to [MIN_BITRATE, MAX_BITRATE] -- VP8 0.25-1.5 Mbit/s
    starting at 0.5, H.264 0.5-3 Mbit/s starting at 1 -- far too little for a sharp 720p picture
    (and the H.264 encoder restarts, with a key frame, whenever the estimate moves by 10 %). The
    headset is on the local network, so the bitrate is pinned (module constants: the encoders
    read them when created and on every REMB update).
    """
    from aiortc.codecs import h264, vpx

    bitrate = int(min(max(int(bitrate), _MIN_REQUEST_BITRATE), _MAX_REQUEST_BITRATE))
    for module in (h264, vpx):
        module.DEFAULT_BITRATE = module.MIN_BITRATE = module.MAX_BITRATE = bitrate
    return bitrate


def prefer_h264(pc: Any) -> None:
    """Offer H.264 before VP8 (aiortc's default order is VP8 first): at the same bitrate it
    looks better, and the headset decodes it in hardware. VP8 stays as the fallback."""
    from aiortc import RTCRtpSender

    codecs = RTCRtpSender.getCapabilities("video").codecs
    h264 = [c for c in codecs if c.mimeType.lower() == "video/h264"]
    if not h264:
        return
    ordered = h264 + [c for c in codecs if c.mimeType.lower() != "video/h264"]
    for transceiver in pc.getTransceivers():
        if transceiver.kind == "video":
            transceiver.setCodecPreferences(ordered)


def answered_video_codec(sdp: str) -> str | None:
    """The codec the answer picked for video (its first payload type), e.g. 'H264'."""
    payload = None
    for line in sdp.splitlines():
        if line.startswith("m=video"):
            fields = line.split()
            payload = fields[3] if len(fields) > 3 else None
        elif payload is not None and line.startswith(f"a=rtpmap:{payload} "):
            return line.split(" ", 1)[1].split("/", 1)[0]
    return None


def _session_description_from_value(value: Any) -> dict[str, str]:
    value = _json_object_from_value(value, "session description")
    sdp = str(value["sdp"])
    desc_type = str(value.get("type", "answer"))
    return {"sdp": sdp, "type": desc_type}


def _candidate_to_json(candidate: Any) -> dict[str, Any]:
    return {
        "candidate": candidate.to_sdp() if hasattr(candidate, "to_sdp") else str(candidate),
        "sdpMid": getattr(candidate, "sdpMid", None),
        "sdpMLineIndex": getattr(candidate, "sdpMLineIndex", None),
    }


def _candidate_from_value(value: Any) -> Any:
    from aiortc.sdp import candidate_from_sdp

    value = _json_object_from_value(value, "ICE candidate")
    candidate_text = str(value.get("candidate", ""))
    if candidate_text.startswith("candidate:"):
        candidate_text = candidate_text[len("candidate:") :]
    candidate = candidate_from_sdp(candidate_text)
    candidate.sdpMid = value.get("sdpMid")
    candidate.sdpMLineIndex = value.get("sdpMLineIndex")
    return candidate


def _json_object_from_value(value: Any, label: str) -> dict[str, Any]:
    if isinstance(value, str):
        import json

        value = json.loads(value)
    if not isinstance(value, dict):
        raise TypeError(f"{label} must be a dict")
    return value
