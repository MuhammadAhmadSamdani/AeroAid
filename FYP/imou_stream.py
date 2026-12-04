#!/usr/bin/env python3
"""Live-view and keyboard-control a local Imou IP camera.

Working URL for this camera:

    rtsp://admin:L28ZPttq@192.168.137.64:554/cam/realmonitor?channel=1&subtype=0

Keys (click the video window first):
    arrows / WASD   pan and tilt
    space           stop
    [ / ]           slower / faster
    m               mute / unmute camera audio
    c               save a snapshot
    v               flip the frame vertically
    h               show/hide on-screen help
    q               quit
"""

import argparse
import base64
import datetime
import hashlib
import os
import queue
import re
import signal
import subprocess
import sys
import threading
import time
import urllib.request
from urllib.parse import quote

os.environ.setdefault("QT_QPA_PLATFORM", "xcb")
os.environ.setdefault("QT_QPA_FONTDIR", "/usr/share/fonts/truetype/dejavu")
os.environ.setdefault("OPENCV_LOG_LEVEL", "ERROR")

# Find FFmpeg even when this terminal started before FFmpeg was added to PATH.
if sys.platform == "win32":
    import glob
    import shutil

    if not shutil.which("ffprobe"):
        local = os.environ.get("LOCALAPPDATA", "")
        hits = glob.glob(os.path.join(local, "Microsoft", "WinGet", "Packages", "Gyan.FFmpeg*", "*", "bin"))
        hits += glob.glob(os.path.join(local, "Microsoft", "WinGet", "Links"))
        for d in hits:
            if os.path.exists(os.path.join(d, "ffprobe.exe")):
                os.environ["PATH"] = d + os.pathsep + os.environ.get("PATH", "")
                break

import cv2
import numpy as np

DEFAULT_IP = "192.168.137.248"
DEFAULT_PORT = 554
DEFAULT_USER = "admin"
DEFAULT_PASS = "L28ZPttq"

# OpenCV waitKeyEx codes: X11, Qt, and legacy 8-bit arrows.
LEFT_KEYS = {65361, 16777234, 81, 2424832}
UP_KEYS = {65362, 16777235, 82, 2490368}
RIGHT_KEYS = {65363, 16777236, 83, 2555904}
DOWN_KEYS = {65364, 16777237, 84, 2621440}


def build_url(ip, port, username, password, path):
    user = quote(username, safe="")
    pwd = quote(password, safe="")
    return f"rtsp://{user}:{pwd}@{ip}:{port}{path}"


def probe_video(url):
    result = subprocess.run(
        [
            "ffprobe",
            "-rtsp_transport",
            "tcp",
            "-timeout",
            "8000000",
            "-v",
            "error",
            "-select_streams",
            "v:0",
            "-show_entries",
            "stream=width,height,avg_frame_rate",
            "-of",
            "csv=p=0",
            url,
        ],
        capture_output=True,
        text=True,
        check=False,
        timeout=15,
    )
    line = result.stdout.strip().splitlines()[-1] if result.stdout.strip() else ""
    parts = line.split(",")
    if len(parts) < 2:
        raise RuntimeError(result.stderr.strip() or "ffprobe could not read the RTSP stream")
    width = int(parts[0])
    height = int(parts[1])
    fps = 20.0
    if len(parts) >= 3 and "/" in parts[2]:
        num, den = parts[2].split("/", 1)
        if int(den):
            fps = int(num) / int(den)
    return width, height, fps


def start_ffmpeg(url, width, height):
    return subprocess.Popen(
        [
            "ffmpeg",
            "-hide_banner",
            "-loglevel",
            "error",
            "-rtsp_transport",
            "tcp",
            "-fflags",
            "nobuffer",
            "-flags",
            "low_delay",
            "-timeout",
            "5000000",
            "-i",
            url,
            "-an",
            "-vf",
            f"scale={width}:{height}",
            "-pix_fmt",
            "bgr24",
            "-f",
            "rawvideo",
            "pipe:1",
        ],
        stdout=subprocess.PIPE,
        # Discard decoder warnings: an unread stderr pipe fills up (small on Windows) and freezes ffmpeg.
        stderr=subprocess.DEVNULL,
        bufsize=width * height * 3,
    )


class AudioPlayer:
    """Play the camera's audio track with ffplay (no window). Mute = stop ffplay."""

    def __init__(self, url, gain_db=20):
        self.url = url
        self.gain_db = gain_db
        self.proc = None

    @property
    def muted(self):
        return self.proc is None or self.proc.poll() is not None

    def unmute(self):
        if not self.muted:
            return
        try:
            self.proc = subprocess.Popen(
                [
                    "ffplay",
                    "-nodisp",
                    "-vn",
                    "-loglevel",
                    "quiet",
                    "-rtsp_transport",
                    "tcp",
                    "-fflags",
                    "nobuffer",
                    "-flags",
                    "low_delay",
                    # The camera mic is very quiet; boost it.
                    "-af",
                    f"volume={self.gain_db}dB",
                    self.url,
                ],
                stdin=subprocess.DEVNULL,
                stdout=subprocess.DEVNULL,
                stderr=subprocess.DEVNULL,
            )
            print(f"[AUDIO] on (boost +{self.gain_db} dB)")
        except FileNotFoundError:
            self.proc = None
            print("[AUDIO] ffplay not found, audio unavailable")

    def mute(self):
        if self.proc is not None and self.proc.poll() is None:
            self.proc.kill()
            self.proc.wait()
        self.proc = None
        print("[AUDIO] muted")

    def toggle(self):
        if self.muted:
            self.unmute()
        else:
            self.mute()
        return "muted" if self.muted else "sound on"


def read_frame(proc, frame_bytes, height, width):
    raw = b""
    while len(raw) < frame_bytes:
        chunk = proc.stdout.read(frame_bytes - len(raw))
        if not chunk:
            return None
        raw += chunk
    return np.frombuffer(raw, dtype=np.uint8).reshape((height, width, 3))


class OnvifPTZ:
    """Talk to the camera's local ONVIF PTZ service on port 80."""

    def __init__(self, host, username, password, invert_pan=False, invert_tilt=False):
        self.host = host
        self.username = username
        self.password = password
        self.invert_pan = invert_pan
        self.invert_tilt = invert_tilt
        self.device_url = f"http://{host}/onvif/device_service"
        self.ptz_url = f"http://{host}/onvif/ptz_service"
        self.profile = "Profile000"
        self.available = False
        self.last_error = ""
        self._queue = queue.Queue(maxsize=8)
        self._worker = threading.Thread(target=self._loop, daemon=True)
        self._moving = False
        self._direction = (0.0, 0.0)
        self._stop_timer = None
        self._release_s = 0.20
        self._connect()
        if self.available:
            self._worker.start()

    def _wsse(self):
        created = datetime.datetime.now(datetime.timezone.utc).strftime("%Y-%m-%dT%H:%M:%S.000Z")
        nonce = os.urandom(16)
        digest = hashlib.sha1(nonce + created.encode() + self.password.encode()).digest()
        return (
            '<wsse:Security xmlns:wsse="http://docs.oasis-open.org/wss/2004/01/oasis-200401-wss-wssecurity-secext-1.0.xsd" '
            'xmlns:wsu="http://docs.oasis-open.org/wss/2004/01/oasis-200401-wss-wssecurity-utility-1.0.xsd">'
            "<wsse:UsernameToken>"
            f"<wsse:Username>{self.username}</wsse:Username>"
            '<wsse:Password Type="http://docs.oasis-open.org/wss/2004/01/oasis-200401-wss-username-token-profile-1.0#PasswordDigest">'
            f"{base64.b64encode(digest).decode()}</wsse:Password>"
            '<wsse:Nonce EncodingType="http://docs.oasis-open.org/wss/2004/01/oasis-200401-wss-soap-message-security-1.0#Base64Binary">'
            f"{base64.b64encode(nonce).decode()}</wsse:Nonce>"
            f"<wsu:Created>{created}</wsu:Created>"
            "</wsse:UsernameToken></wsse:Security>"
        )

    def _call(self, endpoint, xmlns, body, timeout=6):
        envelope = (
            '<?xml version="1.0" encoding="UTF-8"?>'
            '<s:Envelope xmlns:s="http://www.w3.org/2003/05/soap-envelope" '
            'xmlns:tt="http://www.onvif.org/ver10/schema" '
            f"{xmlns}>"
            f"<s:Header>{self._wsse()}</s:Header>"
            f"<s:Body>{body}</s:Body></s:Envelope>"
        )
        req = urllib.request.Request(
            endpoint,
            data=envelope.encode(),
            method="POST",
            headers={"Content-Type": "application/soap+xml; charset=utf-8", "SOAPAction": '""'},
        )
        with urllib.request.urlopen(req, timeout=timeout) as response:
            return response.read().decode("utf-8", "replace")

    def _connect(self):
        try:
            info = self._call(
                self.device_url,
                'xmlns:tds="http://www.onvif.org/ver10/device/wsdl"',
                "<tds:GetDeviceInformation/>",
            )
            model = re.search(r"<tds:Model>(.*?)</tds:Model>", info)
            print(f"[PTZ] Camera model {model.group(1) if model else 'unknown'}")
            media = self._call(
                f"http://{self.host}/onvif/media_service",
                'xmlns:trt="http://www.onvif.org/ver10/media/wsdl"',
                "<trt:GetProfiles/>",
            )
            tokens = re.findall(r'<trt:Profiles[^>]*token="([^"]+)"', media)
            if tokens:
                self.profile = tokens[0]
            self._call(
                self.ptz_url,
                'xmlns:tptz="http://www.onvif.org/ver20/ptz/wsdl"',
                f"<tptz:GetStatus><tptz:ProfileToken>{self.profile}</tptz:ProfileToken></tptz:GetStatus>",
            )
            self.available = True
            print(f"[PTZ] Ready on {self.host} using {self.profile}")
        except Exception as exc:
            self.last_error = str(exc)
            print(f"[PTZ] Unavailable: {exc}")

    def _loop(self):
        while True:
            job = self._queue.get()
            if job is None:
                break
            try:
                job()
            except Exception as exc:
                self.last_error = str(exc)
                print(f"[PTZ] Command failed: {exc}")

    def _submit(self, job):
        if not self.available:
            return
        try:
            self._queue.put_nowait(job)
        except queue.Full:
            try:
                self._queue.get_nowait()
            except queue.Empty:
                pass
            try:
                self._queue.put_nowait(job)
            except queue.Full:
                pass

    def _ptz_xml(self, body):
        xml = self._call(self.ptz_url, "", body)
        if "Fault" in xml:
            reason = re.search(r"<s:Text[^>]*>(.*?)</s:Text>", xml)
            raise RuntimeError(reason.group(1) if reason else "ONVIF PTZ fault")
        return xml

    def _continuous(self, pan, tilt):
        body = (
            '<ContinuousMove xmlns="http://www.onvif.org/ver20/ptz/wsdl">'
            f"<ProfileToken>{self.profile}</ProfileToken>"
            "<Velocity>"
            f'<PanTilt xmlns="http://www.onvif.org/ver10/schema" x="{pan:.3f}" y="{tilt:.3f}"/>'
            "</Velocity>"
            "</ContinuousMove>"
        )
        self._ptz_xml(body)
        print(f"[PTZ] move pan={pan:+.2f} tilt={tilt:+.2f}")

    def _do_stop(self):
        body = (
            f'<Stop xmlns="http://www.onvif.org/ver20/ptz/wsdl">'
            f"<ProfileToken>{self.profile}</ProfileToken>"
            "<PanTilt>true</PanTilt><Zoom>true</Zoom></Stop>"
        )
        self._ptz_xml(body)
        print("[PTZ] stop")

    def _arm_stop(self, delay=None):
        if self._stop_timer is not None:
            self._stop_timer.cancel()
        self._stop_timer = threading.Timer(delay or self._release_s, self._auto_stop)
        self._stop_timer.daemon = True
        self._stop_timer.start()

    def _auto_stop(self):
        self._moving = False
        self._direction = (0.0, 0.0)
        self._submit(self._do_stop)

    def nudge(self, pan=0.0, tilt=0.0, speed=0.30):
        pan = -pan if self.invert_pan else pan
        tilt = -tilt if self.invert_tilt else tilt
        pan *= speed
        tilt *= speed
        direction = (pan, tilt)

        if not self._moving or direction != self._direction:
            self._moving = True
            self._direction = direction
            self._submit(lambda p=pan, t=tilt: self._continuous(p, t))
            # Windows waits ~0.5 s before key auto-repeat starts; bridge that gap so holding a key moves smoothly.
            self._arm_stop(0.6)
            return

        self._arm_stop()

    def stop(self):
        if self._stop_timer is not None:
            self._stop_timer.cancel()
            self._stop_timer = None
        self._moving = False
        self._direction = (0.0, 0.0)
        self._submit(self._do_stop)

    def shutdown(self):
        if self._stop_timer is not None:
            self._stop_timer.cancel()
        if self.available:
            try:
                self._do_stop()
            except Exception:
                pass
            self._queue.put(None)


def draw_overlay(frame, speed, help_on, status, muted):
    lines = [
        f"speed {speed:.2f}   {'MUTED' if muted else 'SOUND ON'}   {status}",
        "hold arrows/WASD to move  space stop  [ ] speed  m mute  v flip  c snap  q quit",
    ]
    if help_on:
        lines[1] = "Click this window, then use the keys above"
    y = 28
    for line in lines:
        cv2.putText(frame, line, (12, y), cv2.FONT_HERSHEY_SIMPLEX, 0.62, (0, 0, 0), 4, cv2.LINE_AA)
        cv2.putText(frame, line, (12, y), cv2.FONT_HERSHEY_SIMPLEX, 0.62, (0, 255, 180), 2, cv2.LINE_AA)
        y += 28


def handle_key(key, ptz, speed):
    if key in LEFT_KEYS or key in (ord("a"), ord("A")):
        ptz.nudge(pan=-1.0, speed=speed)
        return speed, "left"
    if key in RIGHT_KEYS or key in (ord("d"), ord("D")):
        ptz.nudge(pan=1.0, speed=speed)
        return speed, "right"
    if key in UP_KEYS or key in (ord("w"), ord("W")):
        ptz.nudge(tilt=1.0, speed=speed)
        return speed, "up"
    if key in DOWN_KEYS or key in (ord("s"), ord("S")):
        ptz.nudge(tilt=-1.0, speed=speed)
        return speed, "down"
    if key == ord(" "):
        ptz.stop()
        return speed, "stop"
    if key in (ord("["), ord("-")):
        value = max(0.10, round(speed - 0.05, 2))
        return value, f"speed {value:.2f}"
    if key in (ord("]"), ord("="), ord("+")):
        value = min(0.80, round(speed + 0.05, 2))
        return value, f"speed {value:.2f}"
    return speed, None


def save_snapshot(frame):
    name = time.strftime("imou_%Y%m%d_%H%M%S.jpg")
    path = os.path.join(os.path.dirname(os.path.abspath(__file__)), name)
    cv2.imwrite(path, frame)
    print(f"Saved {path}")
    return f"saved {name}"


def parse_args():
    parser = argparse.ArgumentParser(description="Stream and keyboard-control a local Imou IP camera")
    parser.add_argument("--ip", default=os.environ.get("CAMERA_IP", DEFAULT_IP))
    parser.add_argument("--port", type=int, default=int(os.environ.get("CAMERA_PORT", DEFAULT_PORT)))
    parser.add_argument("--username", default=os.environ.get("CAMERA_USER", DEFAULT_USER))
    parser.add_argument("--password", default=os.environ.get("CAMERA_PASS", DEFAULT_PASS))
    parser.add_argument("--substream", action="store_true", help="Lower-resolution H.264 stream")
    parser.add_argument("--native", action="store_true", help="Show full 2880x1620 instead of a scaled window")
    parser.add_argument("--width", type=int, default=1280, help="Display width when not using --native")
    parser.add_argument("--invert-pan", action="store_true", help="Swap left/right if the camera pans the wrong way")
    parser.add_argument("--invert-tilt", action="store_true", help="Swap up/down if the camera tilts the wrong way")
    parser.add_argument("--mute", action="store_true", help="Start with audio muted (press m to unmute)")
    parser.add_argument("--gain", type=int, default=20, help="Audio boost in dB (default 20; try 30 if still quiet)")
    return parser.parse_args()


def main():
    args = parse_args()
    path = "/cam/realmonitor?channel=1&subtype=1" if args.substream else "/cam/realmonitor?channel=1&subtype=0"
    url = build_url(args.ip, args.port, args.username, args.password, path)
    print(f"Connecting to {args.ip}:{args.port}{path}")

    src_w, src_h, src_fps = probe_video(url)
    if args.native or args.substream:
        width, height = src_w, src_h
    else:
        width = args.width
        height = int(src_h * (width / src_w))
        if height % 2:
            height += 1

    print(f"Camera stream {src_w}x{src_h} @ {src_fps:.1f} FPS")
    print(f"Display window {width}x{height}")
    print("Click the video window, then use arrows/WASD to move, space to stop, q to quit")

    ptz = OnvifPTZ(args.ip, args.username, args.password, args.invert_pan, args.invert_tilt)
    frame_bytes = width * height * 3
    proc = start_ffmpeg(url, width, height)
    audio = AudioPlayer(url, args.gain)
    if not args.mute:
        audio.unmute()
    stop = False
    speed = 0.30
    help_on = True
    flip_v = False
    status = "PTZ ready" if ptz.available else "PTZ unavailable"
    def _stop(_sig=None, _frame=None):
        nonlocal stop
        stop = True

    signal.signal(signal.SIGINT, _stop)

    failures = 0
    try:
        while not stop:
            frame = read_frame(proc, frame_bytes, height, width)
            if frame is None:
                failures += 1
                if proc.poll() is not None or failures >= 3:
                    print("Stream stalled, restarting ffmpeg...")
                    proc.kill()
                    proc = start_ffmpeg(url, width, height)
                    failures = 0
                    time.sleep(0.5)
                continue
            failures = 0
            frame = np.ascontiguousarray(frame).copy()
            if flip_v:
                frame = cv2.flip(frame, 0)
            draw_overlay(frame, speed, help_on, status, audio.muted)
            cv2.imshow("Imou Camera", frame)
            key = cv2.waitKeyEx(1)
            if key < 0:
                continue
            if key in (ord("q"), ord("Q")):
                break
            if key == ord("h"):
                help_on = not help_on
                continue
            if key in (ord("v"), ord("V")):
                flip_v = not flip_v
                status = "flip ON" if flip_v else "flip OFF"
                print(f"[VIEW] vertical flip {'ON' if flip_v else 'OFF'}")
                continue
            if key in (ord("m"), ord("M")):
                status = audio.toggle()
                continue
            if key in (ord("c"), ord("C")):
                status = save_snapshot(frame)
                continue
            new_speed, new_status = handle_key(key, ptz, speed)
            speed = new_speed
            if new_status:
                status = new_status
            elif key not in (0xFF, -1):
                print(f"[KEY] unmapped {key}")
    finally:
        audio.mute()
        ptz.shutdown()
        if proc.poll() is None:
            proc.kill()
        cv2.destroyAllWindows()
    return 0


if __name__ == "__main__":
    sys.exit(main())
