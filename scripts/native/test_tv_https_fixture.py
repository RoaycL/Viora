import base64
import http.client
import json
from pathlib import Path
import select
import shutil
import ssl
import subprocess
import sys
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

    def finish(self, terminate=True):
        if terminate:
            self.server.terminate()
        stdout, stderr = self.server.communicate(timeout=6)
        self.assertEqual(stderr, "")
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

    def test_hard_deadline_and_incomplete_summary(self):
        self.launch(timeout=1)
        code, report = self.finish(terminate=False)
        self.assertEqual(code, 1)
        self.assertFalse(report["passed"])
        self.assertIsNone(report["seek_offset"])


if __name__ == "__main__":
    unittest.main()
