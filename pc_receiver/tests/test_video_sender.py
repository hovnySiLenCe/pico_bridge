"""Tests for WebRTC camera preview handling."""

from __future__ import annotations

import asyncio
import json
import sys
import types

import numpy as np
import pytest

from pico_bridge.camera_request import CameraRequest
from pico_bridge.protocol import CMD, HEAD_VR_TO_PC, Packet
from pico_bridge.tcp_server import PicoBridgeServer
from pico_bridge.webrtc_sender import (
    ExternalVideoFrameSource,
    ExternalVideoTrack,
    WebRtcVideoSender,
    _make_rgb_test_frame,
)


class TestCameraRequest:
    def test_from_json_webrtc_defaults(self):
        req = CameraRequest.from_json({"codec": "webrtc"})
        assert req.codec == "webrtc"
        assert req.ip == "0.0.0.0"
        assert req.port == 0
        assert req.width == 1280
        assert req.height == 720
        assert req.fps == 30

    def test_from_json_webrtc_values(self):
        req = CameraRequest.from_json({
            "codec": "webrtc",
            "source": "test-pattern",
            "width": "640",
            "height": "360",
            "fps": "24",
            "bitrate": "1000000",
        })
        assert req.source == "test-pattern"
        assert req.width == 640
        assert req.height == 360
        assert req.fps == 24
        assert req.bitrate == 1_000_000

    def test_rejects_legacy_codec(self):
        with pytest.raises(ValueError):
            CameraRequest.from_json({"codec": "h264", "ip": "10.0.0.1", "port": 1234})


class TestWebRtcPattern:
    def test_make_rgb_test_frame(self):
        frame = _make_rgb_test_frame(32, 16, 2)
        assert frame.shape == (16, 32, 3)
        assert frame.dtype.name == "uint8"

    def test_make_rgb_test_frame_handles_large_frame_index(self):
        frame = _make_rgb_test_frame(32, 16, 10_000)
        assert frame.shape == (16, 32, 3)
        assert frame.dtype.name == "uint8"

    def test_sender_initial_state(self):
        async def send_signal(name, value):
            pass

        sender = WebRtcVideoSender(send_signal)
        assert not sender.is_running

    def test_sender_rejects_non_webrtc_request(self):
        async def send_signal(name, value):
            pass

        sender = WebRtcVideoSender(send_signal)
        req = CameraRequest(codec="h264")
        with pytest.raises(ValueError):
            asyncio.run(sender.start(req))

    def test_sender_cleans_up_when_offer_signal_fails(self, monkeypatch):
        peers = []

        class FakeDescription:
            type = "offer"
            sdp = "fake-sdp"

        class FakePeer:
            def __init__(self, configuration=None):
                self.configuration = configuration
                self.localDescription = FakeDescription()
                self.closed = False
                peers.append(self)

            def on(self, _event):
                def register(handler):
                    return handler

                return register

            def addTrack(self, _track):
                pass

            async def createOffer(self):
                return FakeDescription()

            async def setLocalDescription(self, description):
                self.localDescription = description

            async def close(self):
                self.closed = True

        fake_aiortc = types.SimpleNamespace(
            RTCPeerConnection=FakePeer, RTCConfiguration=lambda iceServers=None: {"iceServers": iceServers}
        )
        monkeypatch.setitem(sys.modules, "aiortc", fake_aiortc)

        async def send_signal(_name, _value):
            raise BrokenPipeError("control connection dropped")

        sender = WebRtcVideoSender(send_signal)

        with pytest.raises(BrokenPipeError):
            asyncio.run(sender.start(CameraRequest(codec="webrtc")))

        assert sender.is_running is False
        assert len(peers) == 1
        assert peers[0].closed is True
        assert peers[0].configuration == {"iceServers": []}  # no STUN on the LAN

    def test_external_frame_source_validates_rgb_uint8(self):
        source = ExternalVideoFrameSource()
        frame = np.zeros((8, 16, 3), dtype=np.uint8)

        seq = source.push(frame)
        frame[:, :, :] = 255
        stored, stored_seq, _ = source.latest()

        assert seq == 1
        assert stored_seq == 1
        assert stored is not None
        assert stored.shape == (8, 16, 3)
        assert stored.sum() == 0

        with pytest.raises(TypeError):
            source.push(np.zeros((8, 16, 3), dtype=np.float32))
        with pytest.raises(ValueError):
            source.push(np.zeros((8, 16), dtype=np.uint8))

    def test_external_video_track_uses_black_frame_before_push(self):
        async def run():
            source = ExternalVideoFrameSource()
            track = ExternalVideoTrack(source, 16, 8, 30)
            frame = await track.recv()
            track.stop()
            return frame

        frame = asyncio.run(run())

        assert frame.width == 16
        assert frame.height == 8
        assert frame.pts == 0

    def test_frames_source_creates_external_track(self):
        async def send_signal(name, value):
            pass

        source = ExternalVideoFrameSource()
        sender = WebRtcVideoSender(send_signal, source="frames", frame_source=source)
        track = sender._create_track(CameraRequest(width=640, height=360, fps=24))
        assert isinstance(track, ExternalVideoTrack)
        assert track.source is source
        track.stop()

    def test_frames_source_requires_frame_source(self):
        async def send_signal(name, value):
            pass

        sender = WebRtcVideoSender(send_signal, source="frames")

        with pytest.raises(RuntimeError, match="ExternalVideoFrameSource"):
            sender._create_track(CameraRequest(width=640, height=480, fps=30))


class TestServerCameraDispatch:
    def _camera_packet(self, value: object) -> Packet:
        payload = json.dumps({"functionName": "StartReceivePcCamera", "value": value}).encode()
        return Packet(head=HEAD_VR_TO_PC, cmd=CMD.TO_CONTROLLER_FUNCTION, data=payload, timestamp=0)

    def _stop_packet(self) -> Packet:
        payload = json.dumps({"functionName": "StopReceivePcCamera", "value": ""}).encode()
        return Packet(head=HEAD_VR_TO_PC, cmd=CMD.TO_CONTROLLER_FUNCTION, data=payload, timestamp=0)

    def _make_server(self, on_camera_request=None, on_camera_stop=None):
        server = PicoBridgeServer(on_camera_request=on_camera_request, on_camera_stop=on_camera_stop)
        writer = _FakeWriter()
        server._writer = writer
        server._connected = True
        return server, writer

    def test_start_camera_dispatches_webrtc_request(self):
        requests: list[CameraRequest] = []
        server, writer = self._make_server(on_camera_request=requests.append)
        cam_dict = {"codec": "webrtc", "width": 1280, "height": 720, "fps": 30}
        asyncio.run(server._handle_function(self._camera_packet(cam_dict), writer))
        assert len(requests) == 1
        assert requests[0].codec == "webrtc"
        assert requests[0].width == 1280

    def test_stop_camera_dispatches(self):
        stopped = []
        server, writer = self._make_server(on_camera_stop=lambda: stopped.append(True))
        asyncio.run(server._handle_function(self._stop_packet(), writer))
        assert stopped == [True]

    def test_start_camera_records_the_local_address_of_the_connection(self):
        requests: list[CameraRequest] = []
        server, writer = self._make_server(on_camera_request=requests.append)
        writer.peername = ("10.198.1.154", 33770)
        writer.sockname = ("10.198.1.229", 63901)
        asyncio.run(server._handle_function(self._camera_packet({"codec": "webrtc"}), writer))
        assert requests[0].local_ip == "10.198.1.229"
        assert CameraRequest.from_json({"local_ip": "1.2.3.4"}).local_ip is None  # never from the headset

    def test_bad_camera_payload_does_not_crash(self):
        requests: list[CameraRequest] = []
        server, writer = self._make_server(on_camera_request=requests.append)
        asyncio.run(server._handle_function(self._camera_packet("not-json-{{{"), writer))
        assert requests == []


class _FakeWriter:
    def __init__(self):
        self._closed = False
        self.writes: list[bytes] = []

    def get_extra_info(self, name: str):
        if name == "peername":
            return getattr(self, "peername", None)
        if name == "sockname":
            return getattr(self, "sockname", None)
        return None

    def is_closing(self) -> bool:
        return self._closed

    def close(self) -> None:
        self._closed = True

    async def wait_closed(self) -> None:
        pass

    def write(self, data: bytes) -> None:
        self.writes.append(data)

    async def drain(self) -> None:
        pass


def test_pin_encoder_bitrate_pins_aiortc_encoders_to_the_request(monkeypatch):
    from aiortc.codecs import h264, vpx

    from pico_bridge.webrtc_sender import pin_encoder_bitrate

    for module in (h264, vpx):
        for name in ("DEFAULT_BITRATE", "MIN_BITRATE", "MAX_BITRATE"):
            monkeypatch.setattr(module, name, getattr(module, name))
    assert pin_encoder_bitrate(8 * 1024 * 1024) == 8 * 1024 * 1024
    encoder = h264.H264Encoder()
    assert encoder.target_bitrate == 8 * 1024 * 1024
    encoder.target_bitrate = 300_000  # a low REMB estimate no longer drags it down
    assert encoder.target_bitrate == 8 * 1024 * 1024
    assert vpx.MAX_BITRATE == 8 * 1024 * 1024
    assert pin_encoder_bitrate(10) == 500_000  # out-of-range requests are clamped
    assert pin_encoder_bitrate(10**9) == 40_000_000


def test_offer_lists_h264_before_vp8():
    import asyncio

    from aiortc import RTCPeerConnection, VideoStreamTrack

    from pico_bridge.webrtc_sender import prefer_h264

    async def offer_codecs():
        pc = RTCPeerConnection()
        pc.addTrack(VideoStreamTrack())
        prefer_h264(pc)
        offer = await pc.createOffer()
        await pc.close()
        names = {}
        order = []
        for line in offer.sdp.splitlines():
            if line.startswith("m=video"):
                order = line.split()[3:]
            elif line.startswith("a=rtpmap:"):
                payload, rest = line[len("a=rtpmap:"):].split(" ", 1)
                names[payload] = rest.split("/")[0]
        return [names[p] for p in order if names[p] != "rtx"]

    codecs = asyncio.run(offer_codecs())
    assert codecs[0] == "H264" and "VP8" in codecs


def test_answered_video_codec_reads_the_first_payload_type():
    from pico_bridge.webrtc_sender import answered_video_codec

    sdp = "v=0\r\nm=audio 9 RTP 111\r\na=rtpmap:111 opus/48000\r\nm=video 9 UDP/TLS/RTP/SAVPF 99 97\r\n" \
          "a=rtpmap:97 VP8/90000\r\na=rtpmap:99 H264/90000\r\n"
    assert answered_video_codec(sdp) == "H264"
    assert answered_video_codec("v=0\r\n") is None


def test_ice_gather_address_skips_loopback_and_wildcards():
    from pico_bridge.webrtc_sender import ice_gather_address

    assert ice_gather_address("10.198.1.229") == "10.198.1.229"
    assert ice_gather_address("::ffff:10.198.1.229") == "10.198.1.229"
    for unusable in (None, "", "127.0.0.1", "::1", "0.0.0.0", "not-an-ip"):
        assert ice_gather_address(unusable) is None


def test_offer_gathers_ice_candidates_on_the_given_address_only():
    """The 2026-12-08 drop: media ran over the Wi-Fi address, which changed at a roam."""
    import asyncio

    from aioice import ice
    from aiortc import RTCConfiguration, RTCPeerConnection, VideoStreamTrack

    from pico_bridge.webrtc_sender import ice_host_addresses

    original = ice.get_host_addresses

    async def candidate_addresses(address):
        pc = RTCPeerConnection(RTCConfiguration(iceServers=[]))  # no STUN: offline test
        pc.addTrack(VideoStreamTrack())
        offer = await pc.createOffer()
        with ice_host_addresses(address):
            await pc.setLocalDescription(offer)
        sdp = pc.localDescription.sdp
        await pc.close()
        return {line.split()[4] for line in sdp.splitlines() if line.startswith("a=candidate:")}

    assert asyncio.run(candidate_addresses("127.0.0.1")) == {"127.0.0.1"}
    assert ice.get_host_addresses is original  # restored afterwards
    assert asyncio.run(candidate_addresses(None)) == set(original(use_ipv4=True, use_ipv6=True))


class TestExternalTrackPacing:
    """Each new frame is encoded once, as soon as it is pushed, stamped with its push time."""

    def test_a_new_frame_goes_out_at_once_and_is_not_repeated(self):
        import threading
        import time

        async def run():
            source = ExternalVideoFrameSource()
            track = ExternalVideoTrack(source, 16, 8, 30)
            source.push(np.full((8, 16, 3), 10, dtype=np.uint8), received_at=time.monotonic() - 0.02)
            first = await track.recv()
            # The next frame comes 60 ms later from another thread (like the camera relay).
            timer = threading.Timer(0.06, source.push, args=(np.full((8, 16, 3), 200, dtype=np.uint8),))
            start = time.monotonic()
            timer.start()
            second = await track.recv()
            waited = time.monotonic() - start
            process = list(track.timing.stages["process"])
            summary = track.timing.summary()
            track.stop()
            return first, second, waited, process, summary

        first, second, waited, process, summary = asyncio.run(run())
        assert first.pts == 0
        assert 0.055 <= waited <= 0.1  # woken by the push, not a fixed 1/fps tick
        assert second.pts == pytest.approx(0.06 * 90_000, abs=0.015 * 90_000)  # the real spacing
        assert process[0] == pytest.approx(20.0, abs=3.0)  # received_at -> pushed, in ms
        assert "(0 repeated)" in summary and "total " in summary

    def test_frames_pushed_back_to_back_are_capped_at_the_frame_rate(self):
        import time

        async def run():
            source = ExternalVideoFrameSource()
            track = ExternalVideoTrack(source, 16, 8, 30)
            source.push(np.zeros((8, 16, 3), dtype=np.uint8))
            await track.recv()
            source.push(np.ones((8, 16, 3), dtype=np.uint8))
            start = time.monotonic()
            await track.recv()
            gap = time.monotonic() - start
            track.stop()
            return gap

        assert asyncio.run(run()) >= 0.8 / 30 - 0.003

    def test_without_new_frames_the_last_one_is_repeated(self, monkeypatch):
        monkeypatch.setattr(ExternalVideoTrack, "_REPEAT_AFTER_S", 0.05)

        async def run():
            source = ExternalVideoFrameSource()
            track = ExternalVideoTrack(source, 16, 8, 30)
            source.push(np.full((8, 16, 3), 50, dtype=np.uint8))
            await track.recv()
            again = await track.recv()
            summary = track.timing.summary()
            track.stop()
            return again, summary

        again, summary = asyncio.run(run())
        assert again.pts > 0
        assert "(1 repeated)" in summary


def test_network_summary_reads_the_receiver_report():
    from pico_bridge.webrtc_sender import network_summary

    outbound = types.SimpleNamespace(type="outbound-rtp", kind="video", bytesSent=6_250_000)
    remote = types.SimpleNamespace(type="remote-inbound-rtp", kind="video", roundTripTime=0.012, jitter=270,
                                   packetsLost=3, packetsReceived=2997)
    text, current = network_summary({"a": outbound, "b": remote}, (0.0, 1_250_000), 5.0)
    assert text == "8.0 Mbit/s, headset: RTT 12 ms, jitter 3 ms, lost 3 (0.1 %)"
    assert current == (5.0, 6_250_000)
    text, _ = network_summary({"a": outbound}, None, 5.0)
    assert text == "no receiver report from the headset yet"
