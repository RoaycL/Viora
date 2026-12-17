import base64
import http.client
import json
from pathlib import Path
import select
import shutil
import socket
import ssl
import subprocess
import sys
import tempfile
import time
import unittest

import tv_https_fixture as fixture


@unittest.skipUnless(sys.platform == "linux" and shutil.which("openssl"), "Linux OpenSSL fixture")
class HttpsFixtureTests(unittest.TestCase):
    def launch(self, timeout=10):
        # The test mimics an alternate device authority without any device dependency.
        script = Path(fixture.__file__)
        self.server = subprocess.Popen(
            [sys.executable, "-B", script, "--timeout", str(timeout), "--device-port", "17432"],
            stdout=subprocess.PIPE, stderr=subprocess.PIPE, text=True,
        )
        self.addCleanup(self.cleanup)
        self.assertTrue(select.select([self.server.stdout], [], [], 15)[0], "host ready deadline")
        ready = json.loads(self.server.stdout.readline())
        self.port = ready["port"]
        self.context = ssl.SSLContext(ssl.PROTOCOL_TLS_CLIENT)
        self.context.load_verify_locations(cadata=base64.b64decode(ready["cert"], validate=True))
        self.headers = {"Host": "127.0.0.1:17432"}
        self.auth = {"Accept-Encoding": "identity", "X-Emby-Authorization": fixture.IDENTITY}

    def cleanup(self):
        if self.server.poll() is None:
            self.server.kill()
        self.server.communicate(timeout=5)

    def finish(self, terminate=True, expected_alerts=None):
        if terminate:
            self.server.terminate()
        stdout, stderr = self.server.communicate(timeout=6)
        if expected_alerts is None:
            self.assertEqual(stderr, "")
        else:
            label = "tv_https_tls_alerts="
            self.assertEqual(len(stderr.splitlines()), 1)
            self.assertTrue(stderr.startswith(label))
            self.assertEqual(json.loads(stderr[len(label):]), expected_alerts)
        return self.server.returncode, json.loads(stdout)

    def exchange(self, method, path, body=None, **headers):
        connection = http.client.HTTPSConnection("127.0.0.1", self.port, context=self.context, timeout=4)
        try:
            connection.request(method, path, body=body, headers={**self.headers, **headers})
            with connection.getresponse() as reply:
                return reply.status, dict(reply.getheaders()), reply.read()
        finally:
            connection.close()

    def metadata(self):
        api = {"Accept": "application/json", **self.auth}
        self.assertEqual(self.exchange("GET", fixture.PUBLIC, **api)[0], 200)
        post = {**api, "Content-Type": "application/json; charset=utf-8"}
        status, _, body = self.exchange("POST", fixture.LOGIN,
                                         b'{"Username":"fixture-user-tv","Pw":"fixture-password-tv"}', **post)
        self.assertEqual(status, 200)
        token = json.loads(body)["AccessToken"]
        self.auth["X-Emby-Token"] = token
        self.auth["X-Emby-Authorization"] += f', Token="{token}"'
        self.assertEqual(self.exchange("POST", fixture.METADATA, b'{"UserId":"fixture-user-tv"}',
                                       **(post | self.auth))[0], 200)

    def media(self, first, last, path=fixture.STREAM, **extra):
        headers = {**self.auth, "Accept": "video/mp4", "Connection": "close",
                   "Range": f"bytes={first}-{last}", "If-Range": fixture.ETAG}
        return self.exchange("GET", path, **(headers | extra))

    def test_pinned_https_exact_media_and_new_verified_offset(self):
        self.launch()
        with self.assertRaises(ssl.SSLCertVerificationError):
            untrusted = http.client.HTTPSConnection("127.0.0.1", self.port, context=ssl.create_default_context())
            try:
                untrusted.connect()
            finally:
                untrusted.close()
        self.metadata()
        sample = fixture.load_sample(fixture.FIXTURE)
        for first, last in [(0, 65_535), (70_000, 70_001), (670_000, 679_999)]:
            self.assert_span(sample, first, last)
        self.assertEqual(self.exchange("POST", fixture.SEEK)[0], 204)
        for first, last in [(670_000, 685_000), (69_000, 69_005), (689_745, 700_025)]:
            self.assert_span(sample, first, last)
        code, report = self.finish()
        self.assertEqual(code, 0)
        self.assertEqual(report, {"passed": True, "metadata_complete": True, "seek_marked": True,
                                  "pre_seek_ranges": 3, "post_seek_ranges": 3,
                                  "seek_offset": 689_745, "rejected": 0})

    def assert_span(self, sample, first, last):
        status, headers, data = self.media(first, last)
        self.assertEqual(status, 206)
        self.assertNotIn("Transfer-Encoding", headers)
        self.assertEqual(headers["Content-Type"], "video/mp4")
        self.assertEqual(headers["Content-Length"], str(last - first + 1))
        self.assertEqual(headers["Content-Range"], f"bytes {first}-{last}/{len(sample)}")
        self.assertEqual(headers["ETag"], fixture.ETAG)
        self.assertEqual(len(data), last - first + 1)
        self.assertEqual(data, sample[first:last + 1])

    def test_no_range_before_metadata_and_no_auth_in_query(self):
        self.launch()
        self.assertEqual(self.media(0, 7)[0], 400)
        self.metadata()
        self.assertEqual(self.media(0, 7, fixture.STREAM + "&api_key=should-not-echo")[0], 400)
        self.assertEqual(self.media(0, 99_999)[0], 416)
        self.assertEqual(self.media(0, 7, **{"If-Range": 'W/"viora-media-v1"'})[0], 400)
        self.assertEqual(self.media(0, 7, **{"X-Emby-Token": "wrong"})[0], 400)
        self.assertEqual(self.media(0, 7)[0], 206)
        self.assertEqual(self.exchange("POST", fixture.SEEK)[0], 204)
        self.assertEqual(self.media(700_000, 700_003)[0], 206)
        code, report = self.finish()
        self.assertEqual(code, 1)
        self.assertFalse(report["passed"])
        self.assertEqual(report["rejected"], 5)

    def test_replaying_only_pre_seek_offsets_does_not_pass(self):
        self.launch()
        self.metadata()
        self.assertEqual(self.media(0, 1)[0], 206)
        self.assertEqual(self.media(650_000, 650_005)[0], 206)
        self.assertEqual(self.exchange("POST", fixture.SEEK)[0], 204)
        self.assertEqual(self.media(650_005, 650_010)[0], 206)
        code, report = self.finish()
        self.assertEqual(code, 1)
        self.assertFalse(report["passed"])
        self.assertEqual(report["rejected"], 0)
        self.assertIsNone(report["seek_offset"])

    def test_certificates_allow_bounded_slow_clock_but_keep_strict_identity_and_expiry(self):
        with tempfile.TemporaryDirectory() as directory:
            fixture.fixture_tls(Path(directory))
            now = int(time.time())

            def verify(offset, ip="127.0.0.1"):
                return subprocess.run(
                    ["openssl", "verify", "-x509_strict", "-purpose", "sslserver",
                     "-verify_ip", ip, "-attime", str(now + offset), "-CAfile", "root.pem",
                     "-no-CApath", "-no-CAstore", "leaf.pem"], cwd=directory,
                    text=True, capture_output=True, timeout=5,
                )

            for offset in (-60, 0, 900):
                self.assertEqual(verify(offset).returncode, 0)
            for offset, ip, code in [(-300, "127.0.0.1", 9), (7_200, "127.0.0.1", 10),
                                     (0, "127.0.0.2", 64)]:
                check = verify(offset, ip)
                self.assertNotEqual(check.returncode, 0)
                self.assertIn(f"error {code} at ", check.stderr)

    def test_failed_tls_reports_only_sanitized_host_categories(self):
        self.launch()
        # The real client verifier should still reject a hostname even when
        # it trusts the fixture CA. The host sees a generic peer alert.
        with socket.create_connection(("127.0.0.1", self.port), timeout=3) as raw:
            with self.assertRaises(ssl.SSLCertVerificationError):
                self.context.wrap_socket(raw, server_hostname="mismatch.invalid")
        with socket.create_connection(("127.0.0.1", self.port), timeout=3) as raw:
            raw.sendall(b"GET /not-tls HTTP/1.1\\r\\n\\r\\n")
            try:
                self.assertEqual(raw.recv(8), b"")
            except ConnectionResetError:
                pass
        code, report = self.finish(expected_alerts={"peer_certificate": 1, "protocol": 1})
        self.assertEqual(code, 1)
        self.assertFalse(report["passed"])
        self.assertFalse(report["metadata_complete"])
        self.assertEqual(report["rejected"], 0)

    def test_tls_alert_mapping_is_bounded_and_does_not_echo_unrecognized_data(self):
        for reason, category in [("SSLV3_ALERT_CERTIFICATE_EXPIRED", "validity"),
                                 ("TLSV1_ALERT_PROTOCOL_VERSION", "protocol"),
                                 ("TLSV1_ALERT_UNKNOWN_CA", "peer_certificate"),
                                 ("unrecognized-private-argument", "other"), (None, "other")]:
            self.assertEqual(fixture.tls_category(reason), category)

    def test_hard_deadline_and_incomplete_summary(self):
        self.launch(timeout=1)
        code, report = self.finish(terminate=False)
        self.assertEqual(code, 1)
        self.assertFalse(report["passed"])
        self.assertIsNone(report["seek_offset"])


if __name__ == "__main__":
    unittest.main()
