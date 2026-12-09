"""Maiordomus transcription service: speech-to-text for Telegram voice notes.

A small HTTP service the Maiordomus server calls on the same host (it listens on 127.0.0.1 only):

    POST /transcribe[?language=es]   body: the raw audio (OGG, MP3, M4A/MP4, WAV, WebM/Matroska)
        headers: Content-Length (required), X-Transcription-Token (when a token is set),
                 X-Transcription-Timeout-Seconds (optional: how long the caller still waits)
        200 {"text": "...", "durationSeconds": 12.3}
        400 bad request or unreadable audio, 401 wrong or missing token, 411 no Content-Length,
        413 body or audio too long, 415 not an allowed audio container, 500 transcription failed,
        503 queue full or the caller's deadline passed before the model could start
    GET /health                       200 {"status": "ok"} (needs the token too when one is set)

Hardening:
    * Only containers recognized by their magic bytes (OGG, MP3, MP4/M4A, WAV, Matroska/WebM) are opened, with that
      demuxer named explicitly and every FFmpeg protocol disabled, so a file cannot make FFmpeg open other files or
      URLs. A file must hold exactly one audio stream, in an allowed codec, and nothing else (no video, not even cover
      art, no subtitles or attachments).
    * At most TRANSCRIPTION_QUEUE requests are admitted at once (waiting or running); more get 503 before their body is
      read. Transcriptions run one at a time. A request whose deadline passed while it waited is dropped before the
      model runs.
    * Sockets time out after TRANSCRIPTION_SOCKET_TIMEOUT seconds of silence, so a slow client cannot hold a slot.
    * With TRANSCRIPTION_TOKEN set, every request must carry it (constant-time comparison).
    * The model is loaded from local files only (provision.sh downloads it once, pinned to a revision).

faster-whisper runs on the CPU; the model is loaded once at startup. Audio is decoded in memory with PyAV and never
written to disk. Transcripts and tokens are never logged.

Settings (environment variables, all optional):
    TRANSCRIPTION_PORT            port on 127.0.0.1 (default 5190)
    TRANSCRIPTION_TOKEN           shared secret the Maiordomus server sends (default: none, no check)
    TRANSCRIPTION_QUEUE           requests admitted at once, waiting or running (default 4)
    TRANSCRIPTION_SOCKET_TIMEOUT  seconds a socket read or write may stall (default 30)
    TRANSCRIPTION_MAX_DEADLINE    longest a request may wait for its turn, in seconds (default 150)
    TRANSCRIPTION_MAX_BYTES       largest request body accepted (default 25 MiB)
    TRANSCRIPTION_MAX_SECONDS     longest audio accepted (default 330, a little over the server's 5-minute cap)
    WHISPER_MODEL                 path of the provisioned model directory, or a faster-whisper model name already
                                  in the local cache (default "small")
    WHISPER_CPU_THREADS           CPU threads for the model (default 4)
    WHISPER_COMPUTE_TYPE          default "int8"
    WHISPER_LANGUAGE              default language when the request names none (default "es")
    WHISPER_BEAM_SIZE             default 5
    WHISPER_MODEL_DIR             cache directory searched for a model given by name (default: the Hugging Face cache)

Decoding is done here rather than by faster-whisper's own decode_audio, which fails with PyAV 19 on newer Pythons
(it passes a 'metadata_errors' argument that PyAV no longer accepts).
"""

import hmac
import io
import json
import logging
import os
import re
import sys
import threading
import time
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from urllib.parse import parse_qs, urlparse

SAMPLE_RATE = 16000
HOST = "127.0.0.1"
TOKEN_HEADER = "X-Transcription-Token"
TIMEOUT_HEADER = "X-Transcription-Timeout-Seconds"


def _int_env(name: str, default: int) -> int:
    raw = os.environ.get(name, "").strip()
    if not raw:
        return default
    try:
        value = int(raw)
    except ValueError:
        sys.exit(f"{name} must be a whole number, but was '{raw}'.")
    if value <= 0:
        sys.exit(f"{name} must be positive, but was {value}.")
    return value


PORT = _int_env("TRANSCRIPTION_PORT", 5190)
TOKEN = os.environ.get("TRANSCRIPTION_TOKEN", "").strip() or None
QUEUE_LIMIT = _int_env("TRANSCRIPTION_QUEUE", 4)
SOCKET_TIMEOUT = _int_env("TRANSCRIPTION_SOCKET_TIMEOUT", 30)
MAX_DEADLINE = _int_env("TRANSCRIPTION_MAX_DEADLINE", 150)
MAX_BYTES = _int_env("TRANSCRIPTION_MAX_BYTES", 25 * 1024 * 1024)
MAX_SECONDS = _int_env("TRANSCRIPTION_MAX_SECONDS", 330)
MODEL_NAME = os.environ.get("WHISPER_MODEL", "").strip() or "small"
CPU_THREADS = _int_env("WHISPER_CPU_THREADS", 4)
COMPUTE_TYPE = os.environ.get("WHISPER_COMPUTE_TYPE", "").strip() or "int8"
DEFAULT_LANGUAGE = os.environ.get("WHISPER_LANGUAGE", "").strip().lower() or "es"
BEAM_SIZE = _int_env("WHISPER_BEAM_SIZE", 5)
MODEL_DIR = os.environ.get("WHISPER_MODEL_DIR", "").strip() or None

LANGUAGE_PATTERN = re.compile(r"^[a-z]{2,3}$")

# Decoders accepted for the one audio stream: what voice notes and common audio files use.
ALLOWED_CODECS = frozenset({
    "opus", "libopus", "vorbis", "libvorbis", "mp3", "mp3float", "aac", "aac_fixed", "flac", "alac",
    "pcm_s16le", "pcm_s24le", "pcm_s32le", "pcm_f32le", "pcm_u8", "pcm_mulaw", "pcm_alaw",
})

# No protocol name matches this, so FFmpeg may open no file or URL besides the in-memory input.
NO_PROTOCOLS = {"protocol_whitelist": "none"}

# The monotonic clock deadlines are measured on; a module attribute so tests can move it.
clock = time.monotonic

log = logging.getLogger("transcription")


class AudioTooLong(Exception):
    pass


class UnsupportedAudio(Exception):
    """Not an allowed container, or not exactly one audio stream in an allowed codec and nothing else."""


def detect_format(data: bytes):
    """The FFmpeg demuxer for the container these bytes start with, or None when it is not an allowed one."""
    if data[:4] == b"OggS":
        return "ogg"
    if data[:3] == b"ID3":
        return "mp3"
    # A bare MPEG audio frame: 11 sync bits, then a version other than 'reserved' and layer I, II or III (not 00, which
    # is AAC in ADTS).
    if len(data) >= 2 and data[0] == 0xFF and (data[1] & 0xE0) == 0xE0 and (data[1] >> 3) & 0x03 != 0x01 and (data[1] >> 1) & 0x03 != 0:
        return "mp3"
    if len(data) >= 12 and data[4:8] == b"ftyp":
        return "mp4"
    if len(data) >= 12 and data[:4] == b"RIFF" and data[8:12] == b"WAVE":
        return "wav"
    if data[:4] == b"\x1a\x45\xdf\xa3":
        return "matroska"
    return None


def check_streams(streams) -> None:
    """Exactly one stream, of type audio, in an allowed codec; raises UnsupportedAudio otherwise."""
    streams = list(streams)
    if len(streams) != 1 or streams[0].type != "audio":
        raise UnsupportedAudio("not exactly one audio stream and nothing else")
    if streams[0].codec_context.name not in ALLOWED_CODECS:
        raise UnsupportedAudio("codec not allowed")


def decode_audio(data: bytes, container_format: str):
    """Decodes the one audio stream into 16 kHz mono float32 samples in [-1, 1)."""
    import av  # Imported here so the request handling can be tested without PyAV.
    import numpy as np

    max_samples = MAX_SECONDS * SAMPLE_RATE
    resampler = av.AudioResampler(format="s16", layout="mono", rate=SAMPLE_RATE)
    chunks = []
    total = 0

    def keep(frames) -> None:
        nonlocal total
        for out in frames:
            samples = out.to_ndarray().reshape(-1)
            total += samples.size
            if total > max_samples:
                raise AudioTooLong()
            chunks.append(samples)

    with av.open(io.BytesIO(data), mode="r", format=container_format, options=NO_PROTOCOLS) as container:
        check_streams(container.streams)
        stream = container.streams[0]
        for frame in container.decode(stream):
            keep(resampler.resample(frame))
        # Flushing the resampler returns the samples it still holds.
        keep(resampler.resample(None))
    if not chunks:
        return np.zeros(0, dtype=np.float32)
    return np.concatenate(chunks).astype(np.float32) / 32768.0


class Transcriber:
    def __init__(self) -> None:
        from faster_whisper import WhisperModel  # Imported here so the request handling can be tested without the model.

        started = time.monotonic()
        self._model = WhisperModel(
            MODEL_NAME,
            device="cpu",
            compute_type=COMPUTE_TYPE,
            cpu_threads=CPU_THREADS,
            download_root=MODEL_DIR,
            # Never reach the network at runtime: the model is provisioned once, pinned (provision.sh).
            local_files_only=True,
        )
        log.info("Model loaded in %.1f s (%s, %d threads).", time.monotonic() - started, COMPUTE_TYPE, CPU_THREADS)

    def transcribe(self, audio, language: str) -> str:
        segments, _ = self._model.transcribe(audio, language=language, beam_size=BEAM_SIZE, vad_filter=True)
        # Segments are produced lazily: the work happens while they are read, inside the caller's lock.
        return " ".join(segment.text.strip() for segment in segments).strip()


def token_matches(sent) -> bool:
    """True when no token is configured, else whether the sent one equals it (constant time)."""
    if TOKEN is None:
        return True
    return sent is not None and hmac.compare_digest(sent.encode("utf-8"), TOKEN.encode("utf-8"))


def deadline_from(header, received_at: float):
    """When the request stops being worth starting: the caller's budget, capped by MAX_DEADLINE; None when invalid."""
    budget = float(MAX_DEADLINE)
    if header is not None:
        try:
            asked = float(header)
        except ValueError:
            return None
        if not asked > 0:  # Also refuses NaN.
            return None
        budget = min(budget, asked)
    return received_at + budget


class Handler(BaseHTTPRequestHandler):
    server_version = "MaiordomusTranscription/1"
    sys_version = ""
    # Seconds a socket read or write may stall (the request line, headers and body included).
    timeout = SOCKET_TIMEOUT
    transcriber = None  # set at startup
    # Requests admitted at once, waiting or running.
    admission = threading.BoundedSemaphore(QUEUE_LIMIT)
    # One transcription at a time: they all share the model's CPU threads.
    model_lock = threading.Lock()

    def do_GET(self) -> None:
        if not token_matches(self.headers.get(TOKEN_HEADER)):
            self._json(401, {"error": "unauthorized"})
        elif urlparse(self.path).path == "/health":
            self._json(200, {"status": "ok"})
        else:
            self._json(404, {"error": "not found"})

    def do_POST(self) -> None:
        received_at = clock()
        # The body of a refused request is never read: the connection is closed after the answer.
        self.close_connection = True
        if not token_matches(self.headers.get(TOKEN_HEADER)):
            self._json(401, {"error": "unauthorized"})
            return

        url = urlparse(self.path)
        if url.path != "/transcribe":
            self._json(404, {"error": "not found"})
            return

        language = (parse_qs(url.query).get("language") or [DEFAULT_LANGUAGE])[0].strip().lower()
        if not LANGUAGE_PATTERN.match(language):
            self._json(400, {"error": "invalid language"})
            return

        deadline = deadline_from(self.headers.get(TIMEOUT_HEADER), received_at)
        if deadline is None:
            self._json(400, {"error": "invalid timeout"})
            return

        length_header = self.headers.get("Content-Length")
        if length_header is None:
            self._json(411, {"error": "Content-Length required"})
            return
        try:
            length = int(length_header)
        except ValueError:
            self._json(400, {"error": "invalid Content-Length"})
            return
        if length <= 0:
            self._json(400, {"error": "empty body"})
            return
        if length > MAX_BYTES:
            self._json(413, {"error": "audio too large"})
            return

        if not self.admission.acquire(blocking=False):
            log.warning("Queue full (%d requests); refused one.", QUEUE_LIMIT)
            self._json(503, {"error": "busy"})
            return
        try:
            self._transcribe(length, language, deadline)
        finally:
            self.admission.release()

    def _transcribe(self, length: int, language: str, deadline: float) -> None:
        try:
            data = self.rfile.read(length)
        except (TimeoutError, OSError) as error:
            log.warning("Reading a request body failed: %s", type(error).__name__)
            return
        if len(data) != length:
            self._json(400, {"error": "incomplete body"})
            return

        container_format = detect_format(data)
        if container_format is None:
            self._json(415, {"error": "unsupported audio format"})
            return

        started = clock()
        try:
            audio = decode_audio(data, container_format)
        except AudioTooLong:
            self._json(413, {"error": "audio too long"})
            return
        except UnsupportedAudio as error:
            log.warning("Refused %s audio (%d bytes): %s.", container_format, length, error)
            self._json(415, {"error": "unsupported audio"})
            return
        except Exception as error:  # PyAV raises its own error types for unreadable input.
            log.warning("Unreadable %s audio (%d bytes): %s", container_format, length, type(error).__name__)
            self._json(400, {"error": "unreadable audio"})
            return
        del data

        duration = audio.size / SAMPLE_RATE
        with self.model_lock:
            if clock() >= deadline:
                # The caller has given up (or is about to): the model's time goes to requests still waited for.
                log.warning("Dropped %.1f s of audio: its deadline passed while it waited.", duration)
                self._json(503, {"error": "deadline passed"})
                return
            try:
                text = self.transcriber.transcribe(audio, language) if audio.size else ""
            except Exception as error:
                log.error("Transcription failed: %s", type(error).__name__)
                self._json(500, {"error": "transcription failed"})
                return

        # Lengths and timings only: the text is the user's.
        log.info("Transcribed %.1f s of audio in %.1f s.", duration, clock() - started)
        self._json(200, {"text": text, "durationSeconds": round(duration, 2)})

    def _json(self, status: int, body: dict) -> None:
        payload = json.dumps(body, ensure_ascii=False).encode("utf-8")
        try:
            self.send_response(status)
            self.send_header("Content-Type", "application/json; charset=utf-8")
            self.send_header("Content-Length", str(len(payload)))
            self.end_headers()
            self.wfile.write(payload)
        except (TimeoutError, OSError) as error:
            # The client is gone or stalled; nothing more to tell it.
            log.warning("Writing an answer failed: %s", type(error).__name__)
            self.close_connection = True

    def log_message(self, format: str, *args) -> None:  # noqa: A002 - BaseHTTPRequestHandler's signature
        # Request lines carry no user content; keep them at debug level.
        log.debug("%s - %s", self.address_string(), format % args)


def main() -> None:
    logging.basicConfig(level=logging.INFO, format="%(levelname)s %(name)s: %(message)s")
    Handler.transcriber = Transcriber()
    server = ThreadingHTTPServer((HOST, PORT), Handler)
    server.daemon_threads = True
    log.info("Listening on http://%s:%d (queue %d, token %s).", HOST, PORT, QUEUE_LIMIT, "required" if TOKEN else "not set")
    try:
        server.serve_forever()
    except KeyboardInterrupt:
        pass
    finally:
        server.server_close()


if __name__ == "__main__":
    main()
