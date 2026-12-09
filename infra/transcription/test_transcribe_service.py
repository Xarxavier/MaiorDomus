"""Unit tests of the transcription service's request handling, without the model.

Run from this directory:  python -m unittest test_transcribe_service
The decoding tests also need PyAV and NumPy (requirements.in); without them they are skipped.
"""

import http.client
import io
import itertools
import threading
import unittest
from unittest import mock

import transcribe_service as svc

try:
    import av
    import numpy as np
except ImportError:  # Only the decoding tests need them.
    av = None

TOKEN = "0123456789abcdef0123456789abcdef"
OGG = b"OggS\x00\x02" + b"\x00" * 64


class FakeAudio:
    """What decode_audio returns, as far as the handler looks at it."""

    def __init__(self, samples: int) -> None:
        self.size = samples


class FakeTranscriber:
    def __init__(self) -> None:
        self.calls = []

    def transcribe(self, audio, language: str) -> str:
        self.calls.append((audio.size, language))
        return "hola"


class DetectFormatTests(unittest.TestCase):
    def test_allowed_containers_are_recognized_by_their_magic_bytes(self):
        cases = {
            b"OggS\x00\x02\x00\x00": "ogg",
            b"ID3\x04\x00\x00\x00\x00": "mp3",
            b"\xff\xfb\x90\x64\x00\x00": "mp3",  # MPEG-1 layer III frame
            b"\xff\xf3\x90\x64\x00\x00": "mp3",  # MPEG-2 layer III frame
            b"\x00\x00\x00\x1cftypM4A \x00\x00": "mp4",
            b"\x00\x00\x00\x1cftypisom\x00\x00": "mp4",
            b"RIFF\x24\x00\x00\x00WAVEfmt ": "wav",
            b"\x1a\x45\xdf\xa3\x9f\x42\x86\x81": "matroska",
        }
        for data, expected in cases.items():
            with self.subTest(data=data):
                self.assertEqual(expected, svc.detect_format(data))

    def test_anything_else_is_refused(self):
        for data in [
            b"",
            b"#EXTM3U\n#EXTINF:1,\nfile:/etc/passwd\n",  # an HLS playlist could make FFmpeg open other files
            b"ffconcat version 1.0\nfile /etc/passwd\n",
            b"\xff\xf1\x50\x80\x00\x1f",  # AAC in ADTS: same sync bits, layer 00
            b"RIFF\x24\x00\x00\x00AVI LIST",
            b"fLaC\x00\x00\x00\x22",
            b"\x89PNG\r\n\x1a\n",
            b"<?xml version='1.0'?>",
        ]:
            with self.subTest(data=data):
                self.assertIsNone(svc.detect_format(data))


class StreamTests(unittest.TestCase):
    def test_one_audio_stream_in_an_allowed_codec_passes(self):
        svc.check_streams([_Stream("audio", "opus")])

    def test_video_extra_audio_other_streams_or_codecs_are_refused(self):
        for streams in [
            [],
            [_Stream("audio", "opus"), _Stream("video", "mjpeg")],  # cover art is a video stream too
            [_Stream("audio", "opus"), _Stream("audio", "opus")],
            [_Stream("audio", "aac"), _Stream("subtitle", "mov_text")],
            [_Stream("video", "h264")],
            [_Stream("audio", "dts")],
        ]:
            with self.subTest(streams=[(s.type, s.codec_context.name) for s in streams]):
                with self.assertRaises(svc.UnsupportedAudio):
                    svc.check_streams(streams)


class _Stream:
    def __init__(self, kind: str, codec: str) -> None:
        self.type = kind
        self.codec_context = mock.Mock()
        self.codec_context.name = codec


class TokenAndDeadlineTests(unittest.TestCase):
    def test_without_a_configured_token_anything_passes(self):
        with mock.patch.object(svc, "TOKEN", None):
            self.assertTrue(svc.token_matches(None))
            self.assertTrue(svc.token_matches("anything"))

    def test_with_a_token_only_the_same_one_passes(self):
        with mock.patch.object(svc, "TOKEN", TOKEN):
            self.assertTrue(svc.token_matches(TOKEN))
            self.assertFalse(svc.token_matches(None))
            self.assertFalse(svc.token_matches(""))
            self.assertFalse(svc.token_matches(TOKEN[:-1]))
            self.assertFalse(svc.token_matches(TOKEN + "x"))

    def test_the_deadline_is_the_callers_budget_capped_by_the_maximum(self):
        with mock.patch.object(svc, "MAX_DEADLINE", 150):
            self.assertEqual(1150.0, svc.deadline_from(None, 1000.0))
            self.assertEqual(1090.0, svc.deadline_from("90", 1000.0))
            self.assertEqual(1150.0, svc.deadline_from("900", 1000.0))
            for invalid in ["0", "-5", "nan", "soon"]:
                with self.subTest(header=invalid):
                    self.assertIsNone(svc.deadline_from(invalid, 1000.0))


class HandlerTests(unittest.TestCase):
    def setUp(self) -> None:
        self.transcriber = FakeTranscriber()

        class TestHandler(svc.Handler):
            transcriber = self.transcriber
            admission = threading.BoundedSemaphore(2)
            model_lock = threading.Lock()

        self.handler = TestHandler
        self.server = svc.ThreadingHTTPServer(("127.0.0.1", 0), TestHandler)
        self.server.daemon_threads = True
        self.thread = threading.Thread(target=self.server.serve_forever, daemon=True)
        self.thread.start()
        patcher = mock.patch.object(svc, "decode_audio", lambda data, fmt: FakeAudio(16000 * 3))
        patcher.start()
        self.addCleanup(patcher.stop)

    def tearDown(self) -> None:
        self.server.shutdown()
        self.server.server_close()
        self.thread.join(timeout=5)

    def request(self, method: str, path: str, body: bytes = b"", headers=None):
        connection = http.client.HTTPConnection("127.0.0.1", self.server.server_address[1], timeout=5)
        try:
            connection.request(method, path, body=body if method == "POST" else None, headers=headers or {})
            response = connection.getresponse()
            return response.status, response.read()
        finally:
            connection.close()

    def test_an_allowed_container_is_transcribed(self):
        status, body = self.request("POST", "/transcribe?language=en", OGG)

        self.assertEqual(200, status)
        self.assertIn(b'"text": "hola"', body)
        self.assertEqual([(48000, "en")], self.transcriber.calls)

    def test_an_unknown_container_is_refused_with_415_before_decoding(self):
        with mock.patch.object(svc, "decode_audio", side_effect=AssertionError("must not decode")):
            status, _ = self.request("POST", "/transcribe", b"#EXTM3U\nfile:/etc/passwd\n")

        self.assertEqual(415, status)
        self.assertEqual([], self.transcriber.calls)

    def test_a_refused_stream_layout_is_415(self):
        with mock.patch.object(svc, "decode_audio", side_effect=svc.UnsupportedAudio("video stream")):
            status, _ = self.request("POST", "/transcribe", OGG)

        self.assertEqual(415, status)

    def test_a_body_over_the_size_limit_is_refused_unread(self):
        with mock.patch.object(svc, "MAX_BYTES", 16):
            status, _ = self.request("POST", "/transcribe", OGG)

        self.assertEqual(413, status)
        self.assertEqual([], self.transcriber.calls)

    def test_a_full_queue_answers_503(self):
        # Every admission slot is taken by requests in progress.
        self.assertTrue(self.handler.admission.acquire(blocking=False))
        self.assertTrue(self.handler.admission.acquire(blocking=False))
        try:
            status, body = self.request("POST", "/transcribe", OGG)
        finally:
            self.handler.admission.release()
            self.handler.admission.release()

        self.assertEqual(503, status)
        self.assertIn(b"busy", body)
        self.assertEqual([], self.transcriber.calls)
        # The slots are back once they are released.
        self.assertEqual(200, self.request("POST", "/transcribe", OGG)[0])

    def test_a_request_whose_deadline_passed_while_it_waited_is_dropped(self):
        ticks = itertools.chain([1000.0], itertools.repeat(1000.0 + 91))
        with mock.patch.object(svc, "clock", lambda: next(ticks)):
            status, body = self.request("POST", "/transcribe", OGG, {svc.TIMEOUT_HEADER: "90"})

        self.assertEqual(503, status)
        self.assertIn(b"deadline", body)
        self.assertEqual([], self.transcriber.calls)

    def test_an_invalid_timeout_header_is_refused(self):
        status, _ = self.request("POST", "/transcribe", OGG, {svc.TIMEOUT_HEADER: "-1"})

        self.assertEqual(400, status)

    def test_with_a_token_every_request_must_carry_it(self):
        with mock.patch.object(svc, "TOKEN", TOKEN):
            missing = self.request("POST", "/transcribe", OGG)[0]
            wrong = self.request("POST", "/transcribe", OGG, {svc.TOKEN_HEADER: "x" * len(TOKEN)})[0]
            health = self.request("GET", "/health")[0]
            right = self.request("POST", "/transcribe", OGG, {svc.TOKEN_HEADER: TOKEN})[0]
            health_right = self.request("GET", "/health", headers={svc.TOKEN_HEADER: TOKEN})[0]

        self.assertEqual([401, 401, 401, 200, 200], [missing, wrong, health, right, health_right])
        self.assertEqual(1, len(self.transcriber.calls))

    def test_an_invalid_language_is_refused(self):
        self.assertEqual(400, self.request("POST", "/transcribe?language=../x", OGG)[0])


@unittest.skipIf(av is None, "PyAV and NumPy are not installed")
class DecodeTests(unittest.TestCase):
    """Real decoding with PyAV, on audio made here: no model, no files."""

    @staticmethod
    def make(container: str, codec: str, rate: int = 48000, video: bool = False, audio_streams: int = 1) -> bytes:
        buffer = io.BytesIO()
        with av.open(buffer, mode="w", format=container) as output:
            streams = []
            for _ in range(audio_streams):
                stream = output.add_stream(codec, rate=rate)
                stream.layout = "mono"
                streams.append(stream)
            picture = None
            if video:
                picture = output.add_stream("mpeg4", rate=10)
                picture.width, picture.height, picture.pix_fmt = 64, 64, "yuv420p"
            t = np.arange(rate) / rate
            samples = (np.sin(2 * np.pi * 440 * t) * 10000).astype(np.int16).reshape(1, -1)
            for stream in streams:
                frame = av.AudioFrame.from_ndarray(samples, format="s16", layout="mono")
                frame.sample_rate = rate
                for packet in itertools.chain(stream.encode(frame), stream.encode(None)):
                    output.mux(packet)
            if picture is not None:
                image = av.VideoFrame.from_ndarray(np.zeros((64, 64, 3), dtype=np.uint8), format="rgb24")
                for packet in itertools.chain(picture.encode(image), picture.encode(None)):
                    output.mux(packet)
        return buffer.getvalue()

    def test_each_allowed_container_decodes_to_16_khz_mono(self):
        for container, codec, rate in [("ogg", "libopus", 48000), ("mp4", "aac", 44100), ("wav", "pcm_s16le", 16000), ("webm", "libopus", 48000)]:
            with self.subTest(container=container):
                data = self.make(container, codec, rate)
                audio = svc.decode_audio(data, svc.detect_format(data))
                self.assertAlmostEqual(1.0, audio.size / svc.SAMPLE_RATE, delta=0.1)

    def test_a_file_with_a_video_stream_is_refused(self):
        data = self.make("mp4", "aac", 44100, video=True)

        with self.assertRaises(svc.UnsupportedAudio):
            svc.decode_audio(data, svc.detect_format(data))

    def test_a_file_with_two_audio_streams_is_refused(self):
        data = self.make("matroska", "libopus", audio_streams=2)

        with self.assertRaises(svc.UnsupportedAudio):
            svc.decode_audio(data, svc.detect_format(data))

    def test_audio_over_the_length_limit_is_refused(self):
        data = self.make("wav", "pcm_s16le", 16000)

        with mock.patch.object(svc, "MAX_SECONDS", 0.5):
            with self.assertRaises(svc.AudioTooLong):
                svc.decode_audio(data, "wav")

    def test_data_that_does_not_match_the_named_container_is_unreadable(self):
        data = self.make("ogg", "libopus")

        with self.assertRaises(Exception) as raised:
            svc.decode_audio(data, "mp3")
        self.assertNotIsInstance(raised.exception, svc.UnsupportedAudio)

    def test_no_protocol_may_be_opened_from_the_input(self):
        # An HLS playlist naming a local file opens it by default; with the protocols disabled it cannot. (The playlist
        # never reaches av.open in the service: detect_format refuses it first. This checks the second line of defense.)
        playlist = b"#EXTM3U\n#EXT-X-TARGETDURATION:2\n#EXTINF:1.0,\nfile:" + __file__.encode() + b"\n#EXT-X-ENDLIST\n"

        with self.assertRaises(Exception):
            av.open(io.BytesIO(playlist), format="hls", options=svc.NO_PROTOCOLS).close()


if __name__ == "__main__":
    unittest.main()
