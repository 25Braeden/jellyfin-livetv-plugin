#!/usr/bin/env python3
"""LOCAL ONLY: provider-HLS and WebSocket compatibility acceptance checks.

Uses the existing Jellyfin/fake-stream stack and test account B. A temporary local test HTTP
server supplies an HLS version of Test Movies; tuner2.m3u is restored and the guide refreshed
before exit. No real provider or mobile client is contacted.

Reads JELLYFIN_API_KEY through nocode_experiment; credentials are never printed.
"""

import base64
import hashlib
import http.server
import json
import os
import pathlib
import socket
import struct
import sys
import threading
import time
import urllib.parse

sys.path.insert(0, str(pathlib.Path(__file__).resolve().parent))
import gate3_test as gate3  # noqa: E402
import nocode_experiment as n  # noqa: E402

TUNER2_M3U = n.tuner_file("tuner2")
PLAYLIST = """#EXTM3U
#EXT-X-VERSION:3
#EXT-X-TARGETDURATION:601
#EXT-X-MEDIA-SEQUENCE:0
#EXTINF:600.4643,
segment.ts?ch=wave1_hls
"""


class ProviderHandler(http.server.BaseHTTPRequestHandler):
    def do_GET(self):
        self._serve(body=True)

    def do_HEAD(self):
        self._serve(body=False)

    def _serve(self, body):
        path = urllib.parse.urlsplit(self.path).path
        if path == "/provider.m3u8":
            payload = PLAYLIST.encode()
            content_type = "application/vnd.apple.mpegurl"
        elif path == "/segment.ts":
            payload = (n.ROOT / "test-media" / "live1.ts").read_bytes()
            content_type = "video/mp2t"
        else:
            self.send_error(404)
            return
        self.send_response(200)
        self.send_header("Content-Type", content_type)
        self.send_header("Content-Length", str(len(payload)))
        self.end_headers()
        if body:
            try:
                self.wfile.write(payload)
            except (BrokenPipeError, ConnectionResetError):
                pass

    def log_message(self, fmt, *args):
        pass


class WebSocket:
    def __init__(self, api):
        target = urllib.parse.urlsplit(n.BASE)
        self.sock = socket.create_connection((target.hostname, target.port), timeout=15)
        self.sock.settimeout(15)
        self.buffer = b""
        key = base64.b64encode(os.urandom(16)).decode()
        request = (
            "GET /socket?deviceId=wave1-compatibility HTTP/1.1\r\n"
            f"Host: {target.netloc}\r\n"
            "Upgrade: websocket\r\n"
            "Connection: Upgrade\r\n"
            f"Sec-WebSocket-Key: {key}\r\n"
            "Sec-WebSocket-Version: 13\r\n"
            f"Authorization: {api.auth}\r\n\r\n"
        )
        self.sock.sendall(request.encode())
        while b"\r\n\r\n" not in self.buffer:
            chunk = self.sock.recv(4096)
            if not chunk:
                raise RuntimeError("WebSocket closed during handshake")
            self.buffer += chunk
            if len(self.buffer) > 65536:
                raise RuntimeError("WebSocket handshake too large")
        headers, self.buffer = self.buffer.split(b"\r\n\r\n", 1)
        lines = headers.decode("iso-8859-1").split("\r\n")
        if " 101 " not in lines[0]:
            raise RuntimeError(f"WebSocket handshake: {lines[0]}")
        expected = base64.b64encode(hashlib.sha1((key + "258EAFA5-E914-47DA-95CA-C5AB0DC85B11").encode()).digest()).decode()
        accept = next((line.split(":", 1)[1].strip() for line in lines[1:] if line.lower().startswith("sec-websocket-accept:")), "")
        if accept != expected:
            raise RuntimeError("WebSocket handshake accept mismatch")

    def _read(self, count):
        while len(self.buffer) < count:
            chunk = self.sock.recv(65536)
            if not chunk:
                raise RuntimeError("WebSocket closed")
            self.buffer += chunk
        result, self.buffer = self.buffer[:count], self.buffer[count:]
        return result

    def _send_frame(self, opcode, payload):
        mask = os.urandom(4)
        header = bytearray([0x80 | opcode])
        if len(payload) < 126:
            header.append(0x80 | len(payload))
        elif len(payload) < 65536:
            header.append(0x80 | 126)
            header.extend(struct.pack("!H", len(payload)))
        else:
            header.append(0x80 | 127)
            header.extend(struct.pack("!Q", len(payload)))
        masked = bytes(value ^ mask[index % 4] for index, value in enumerate(payload))
        self.sock.sendall(header + mask + masked)

    def send_text(self, value):
        self._send_frame(1, json.dumps(value).encode())

    def receive_text(self):
        parts = []
        while True:
            first, second = self._read(2)
            final, opcode = bool(first & 0x80), first & 0x0F
            length = second & 0x7F
            if length == 126:
                length = struct.unpack("!H", self._read(2))[0]
            elif length == 127:
                length = struct.unpack("!Q", self._read(8))[0]
            mask = self._read(4) if second & 0x80 else None
            payload = self._read(length)
            if mask:
                payload = bytes(value ^ mask[index % 4] for index, value in enumerate(payload))
            if opcode == 8:
                raise RuntimeError("WebSocket close frame")
            if opcode == 9:
                self._send_frame(10, payload)
                continue
            if opcode in (0, 1):
                parts.append(payload)
                if final:
                    return b"".join(parts).decode()

    def close(self):
        self.sock.close()


def leaks(value, markers):
    if isinstance(value, bytes):
        value = value.decode(errors="replace")
    elif not isinstance(value, str):
        value = json.dumps(value)
    return [marker for marker in markers if marker in value]


def playlist_lines(body):
    return [line for line in body.decode(errors="replace").splitlines() if line and not line.startswith("#")]


def main():
    admin = n.Api(n.load_api_key(), "wave1-admin")
    st, status = admin.get("/LiveTvAccess/Status")
    gate3.check("local plugin status is Healthy before compatibility test", st == 200 and status.get("State") == "Healthy", f"HTTP {st}")
    if st != 200 or status.get("State") != "Healthy":
        raise SystemExit("Start the local stack and complete plugin setup before running this test.")

    api, uid, _ = n.login("B", "wave1-B")
    original = TUNER2_M3U.read_bytes()
    old_id = gate3.channel(n.expected_channels(), "Test Movies", "tuner2")
    server = http.server.ThreadingHTTPServer(("127.0.0.1", 0), ProviderHandler)
    server.daemon_threads = True
    thread = threading.Thread(target=server.serve_forever, daemon=True)
    thread.start()
    provider_url = f"http://host.docker.internal:{server.server_port}/provider.m3u8?ch=wave1_hls"
    markers = ("host.docker.internal", "ch=wave1_hls", "fakestreams", "/tuners/", "LiveStreamFiles")
    changed = False
    ws = None
    media_source = {}
    play_session = None

    try:
        updated = original.replace(b"http://fakestreams/clip2.mp4?ch=movies1", provider_url.encode())
        if updated == original:
            raise RuntimeError("Test Movies fixture URL was not found")
        changed = True
        TUNER2_M3U.write_bytes(updated)
        refresh = n.run_task(admin, "RefreshGuide")
        channel_id = gate3.channel(n.expected_channels(), "Test Movies", "tuner2")
        visible = gate3.wait_for(lambda: channel_id in gate3.visible(api, uid)[1], timeout=30)
        gate3.check("provider-HLS channel is refreshed, tagged and visible to B", refresh == "Completed" and channel_id != old_id and visible, f"refresh {refresh}")

        profile = {
            "MaxStreamingBitrate": 120000000,
            "DirectPlayProfiles": [{"Container": "webm", "Type": "Video"}],
            "TranscodingProfiles": [{
                "Container": "ts", "Type": "Video", "AudioCodec": "aac", "VideoCodec": "h264",
                "Context": "Streaming", "Protocol": "hls", "MaxAudioChannels": "2", "MinSegments": 1,
                "BreakOnNonKeyFrames": True,
            }],
        }
        st, info = api.post(f"/Items/{channel_id}/PlaybackInfo", {"UserId": uid, "AutoOpenLiveStream": True, "DeviceProfile": profile}, userId=uid)
        media_source = info["MediaSources"][0] if st == 200 and info.get("MediaSources") else {}
        play_session = info.get("PlaySessionId") if st == 200 else None
        gate3.check("provider-HLS PlaybackInfo is playable and scrubs source fields",
                    st == 200 and bool(media_source.get("LiveStreamId")) and not media_source.get("Path")
                    and not media_source.get("EncoderPath") and not media_source.get("RequiredHttpHeaders") and not leaks(info, markers),
                    f"HTTP {st} {leaks(info, markers) if st == 200 else ''}")

        transcoding_url = media_source.get("TranscodingUrl")
        st_master, master = gate3.raw_get(api, transcoding_url) if transcoding_url else (None, b"")
        sub = next(iter(playlist_lines(master)), None)
        base = transcoding_url.split("?")[0].rsplit("/", 1)[0] if transcoding_url else ""
        st_media, media = gate3.raw_get(api, f"{base}/{sub}", timeout=90) if sub else (st_master, b"")
        segments = playlist_lines(media) if st_media == 200 else []
        st_segment, segment = gate3.raw_get(api, f"{base}/{segments[0]}", timeout=90) if segments else (st_media, b"")
        gate3.check("Jellyfin master HLS manifest has no provider URL", st_master == 200 and not leaks(master, markers), f"HTTP {st_master} {leaks(master, markers)}")
        gate3.check("Jellyfin media HLS manifest has no provider URL", st_media == 200 and bool(segments) and not leaks(media, markers), f"HTTP {st_media} {leaks(media, markers)}")
        gate3.check("provider HLS plays through a Jellyfin HLS segment", st_segment == 200 and segment[:1] == b"G", f"HTTP {st_segment}, {len(segment)} bytes")

        sessions = []
        active = []
        ws_error = ""
        try:
            ws = WebSocket(api)
            ws.send_text({"MessageType": "SessionsStart", "Data": "0,500"})
            time.sleep(0.5)
            n.report_playing(api, media_source, play_session, channel_id)
            deadline = time.time() + 20
            while time.time() < deadline:
                message = json.loads(ws.receive_text())
                if message.get("MessageType") != "Sessions":
                    continue
                sessions.append(message)
                active = [s for s in (message.get("Data") or [])
                          if (s.get("NowPlayingItem") or {}).get("Id", "").replace("-", "") == channel_id]
                if active:
                    break
        except (OSError, RuntimeError, ValueError) as exc:
            ws_error = type(exc).__name__
        gate3.check("Sessions WebSocket reports active provider-HLS playback", bool(active), ws_error)
        gate3.check("Sessions WebSocket messages contain no provider URL", bool(sessions) and not leaks(sessions, markers), str(leaks(sessions, markers)))
        sources = [source for session in active for source in ((session.get("NowPlayingItem") or {}).get("MediaSources") or [])]
        gate3.check("Sessions WebSocket exposes no live media source paths or headers",
                    bool(active) and all(not source.get("Path") and not source.get("EncoderPath") and not source.get("RequiredHttpHeaders") for source in sources),
                    f"{len(sources)} source(s)")
    finally:
        try:
            if ws:
                ws.close()
            if play_session and media_source.get("LiveStreamId"):
                gate3.stop(api, media_source, play_session, channel_id)
            server.shutdown()
            server.server_close()
            thread.join(timeout=5)
        finally:
            if changed:
                TUNER2_M3U.write_bytes(original)
                restored = n.run_task(admin, "RefreshGuide")
                gate3.check("tuner fixture and guide restored", TUNER2_M3U.read_bytes() == original and restored == "Completed", f"refresh {restored}")

    failed = [result for result in gate3.results if not result[1]]
    print(f"\n{len(gate3.results) - len(failed)}/{len(gate3.results)} checks passed")
    sys.exit(1 if failed else 0)


if __name__ == "__main__":
    main()
