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
    def launch(self, timeout=10, catalog=None, verified=False, resume=None, caption=None):
        # The test mimics an alternate device authority without any device dependency.
        script = Path(fixture.__file__)
        args = [sys.executable, "-B", script, "--timeout", str(timeout), "--device-port", "17432"]
        if catalog is not None:
            args.extend(("--catalog", catalog))
        if verified:
            args.append("--verified")
        if resume:
            args.extend(("--resume", resume))
        if caption:
            args.extend(("--caption", caption))
        self.server = subprocess.Popen(
            args,
            stdout=subprocess.PIPE, stderr=subprocess.PIPE, text=True,
        )
        self.addCleanup(self.cleanup, self.server)
        self.assertTrue(select.select([self.server.stdout], [], [], 15)[0], "host ready deadline")
        ready = json.loads(self.server.stdout.readline())
        self.port = ready["port"]
        self.context = ssl.SSLContext(ssl.PROTOCOL_TLS_CLIENT)
        self.context.load_verify_locations(cadata=base64.b64decode(ready["cert"], validate=True))
        self.headers = {"Host": "127.0.0.1:17432"}
        self.auth = {"Accept-Encoding": "identity", "X-Emby-Authorization": fixture.IDENTITY}

    @staticmethod
    def cleanup(server):
        if server.poll() is None:
            server.kill()
        server.communicate(timeout=5)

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

    def login(self):
        api = {"Accept": "application/json", **self.auth}
        self.assertEqual(self.exchange("GET", fixture.PUBLIC, **api)[0], 200)
        post = {**api, "Content-Type": "application/json; charset=utf-8"}
        status, _, body = self.exchange("POST", fixture.LOGIN,
                                         b'{"Username":"fixture-user-tv","Pw":"fixture-password-tv"}', **post)
        self.assertEqual(status, 200)
        token = json.loads(body)["AccessToken"]
        self.auth["X-Emby-Token"] = token
        self.auth["X-Emby-Authorization"] += f', Token="{token}"'

    def metadata(self):
        self.login()
        self.assertEqual(self.exchange("POST", fixture.METADATA, b'{"UserId":"fixture-user-tv"}',
                                       **self.auth, Accept="application/json",
                                       **{"Content-Type": "application/json; charset=utf-8"})[0], 200)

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

    def verified_probe(self):
        return self.exchange("GET", fixture.STREAM, **self.auth, Accept="video/mp4", Connection="close",
                             Range="bytes=0-0")

    def test_verified_probe_is_not_decoder_or_seek_evidence(self):
        self.launch(verified=True)
        self.metadata()
        sample = fixture.load_sample(fixture.FIXTURE) + fixture.VERIFIED_TAIL
        status, headers, probe = self.verified_probe()
        self.assertEqual(status, 206)
        self.assertEqual((headers["ETag"], headers["Content-Range"], probe),
                         (fixture.VERIFIED_ETAG, f"bytes 0-0/{len(sample)}", sample[:1]))
        tagged = {"If-Range": fixture.VERIFIED_ETAG}
        self.assertEqual(self.media(0, 32_767, **tagged)[2], sample[:32_768])
        self.assertEqual(self.exchange("POST", fixture.SEEK)[0], 204)
        self.assertEqual(self.media(690_000, 690_031, **tagged)[2], sample[690_000:690_032])
        code, report = self.finish()
        self.assertEqual(code, 0)
        self.assertEqual(report, {"passed": True, "metadata_complete": True, "seek_marked": True, "probes": 1,
                                  "pre_seek_ranges": 1, "post_seek_ranges": 1, "seek_offset": 690_000,
                                  "verified": True, "representation_size": len(sample), "rejected": 0})

    def test_verified_rejects_probe_only_seek_duplicate_and_old_tag(self):
        self.launch(verified=True)
        self.metadata()
        self.assertEqual(self.verified_probe()[0], 206)
        self.assertEqual(self.exchange("POST", fixture.SEEK)[0], 400)
        self.assertEqual(self.verified_probe()[0], 400)
        self.assertEqual(self.media(0, 16)[0], 400)
        self.assertEqual(self.media(0, 0, **{"If-Range": fixture.VERIFIED_ETAG})[0], 400)
        code, report = self.finish()
        self.assertEqual(code, 1)
        self.assertEqual(report["rejected"], 4)
        self.assertEqual(report["probes"], 1)
        self.assertEqual(report["pre_seek_ranges"], 0)
        self.assertFalse(report["passed"])

    def test_verified_catalog_requires_independent_bytes_from_explicit_version(self):
        for decode in (False, True):
            with self.subTest(decode=decode):
                self.launch(catalog="playback", verified=True)
                self.playback_pages()
                self.assert_versions()
                self.assertEqual(self.verified_probe()[0], 206)
                if decode:
                    self.assertEqual(self.media(0, 31, **{"If-Range": fixture.VERIFIED_ETAG})[0], 206)
                code, report = self.finish()
                self.assertEqual(code, int(not decode))
                self.assertEqual((report["probes"], report["metadata"]), (1, 1))
                self.assertEqual((report["media_ranges"], report["fresh_bytes"]), (int(decode), 32 * decode))
                self.assertEqual(report["passed"], decode)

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


    def catalog_get(self, path, **headers):
        return self.exchange("GET", path, **({"Accept": "application/json", **self.auth} | headers))

    def views(self):
        self.login()
        status, _, body = self.catalog_get(fixture.VIEWS)
        self.assertEqual(status, 200)
        self.assertEqual(json.loads(body), {
            "ServerId": "fixture-server-tv", "UserId": "fixture-user-tv", "StartIndex": 0, "TotalRecordCount": 1,
            "Items": [{"ServerId": "fixture-server-tv", "UserId": "fixture-user-tv",
                       "Id": "films", "Name": "测试电影"}],
        })

    def assert_page(self, offset, total, expected):
        status, _, body = self.catalog_get(fixture.catalog_items(offset))
        self.assertEqual(status, 200)
        scope = {"ServerId": "fixture-server-tv", "UserId": "fixture-user-tv", "ParentId": "films"}
        self.assertEqual(json.loads(body), {
            **scope, "StartIndex": offset, "TotalRecordCount": total,
            "Items": [{**scope, "Id": identifier, "Name": title, "Type": "Movie"} for identifier, title in expected],
        })

    def assert_catalog_summary(self, mode, pages, rows, status, rejected=0):
        code, summary = self.finish()
        self.assertEqual(code, int(rejected > 0))
        self.assertEqual(summary, {"passed": not rejected, "catalog": mode, "views": 1, "pages": pages,
                                   "rows": rows, "terminal_status": status, "rejected": rejected})

    def test_catalog_returns_bound_rows_and_distinct_ids_for_same_title(self):
        self.launch(catalog="multi")
        self.views()
        self.assert_page(0, 3, [("film-decoy-a", "夜航"), ("film-decoy-b", "星图")])
        self.assert_page(2, 3, [("film-tv", "夜航")])
        self.assert_catalog_summary("multi", 2, 3, 200)

    def test_catalog_delivers_confirmed_empty_without_followup(self):
        self.launch(catalog="empty")
        self.views()
        self.assert_page(0, 0, [])
        self.assert_catalog_summary("empty", 1, 0, 200)

    def test_catalog_preserves_http_failure_not_empty_body_success(self):
        self.launch(catalog="failure")
        self.views()
        self.assert_page(0, 3, [("film-decoy-a", "夜航"), ("film-decoy-b", "星图")])
        status, _, body = self.catalog_get(fixture.catalog_items(2))
        self.assertEqual((status, body), (503, b""))
        self.assert_catalog_summary("failure", 2, 2, 503)

    def test_catalog_rejects_wrong_account_headers_cursor_and_all_playback(self):
        self.launch(catalog="multi")
        self.views()
        target = fixture.catalog_items(0)
        for request in [
            lambda: self.catalog_get(fixture.catalog_items(2)),
            lambda: self.catalog_get(target.replace("/fixture-user-tv/", "/wrong-account/")),
            lambda: self.catalog_get(target.replace("ParentId=films", "ParentId=wrong-view")),
            lambda: self.catalog_get(target.replace("Limit=100", "Limit=99")),
            lambda: self.catalog_get(target + "&api_key=do-not-echo"),
            lambda: self.catalog_get(target, **{"X-Emby-Token": "wrong"}),
            lambda: self.catalog_get(target, **{"Range": "bytes=0-15"}),
            lambda: self.exchange("POST", fixture.METADATA, b'{"UserId":"fixture-user-tv"}',
                                  **self.auth, Accept="application/json",
                                  **{"Content-Type": "application/json; charset=utf-8"}),
            lambda: self.exchange("POST", fixture.SEEK),
            lambda: self.media(0, 15),
        ]:
            status, _, body = request()
            self.assertEqual((status, body), (400, b""))
        self.assert_page(0, 3, [("film-decoy-a", "夜航"), ("film-decoy-b", "星图")])
        self.assert_page(2, 3, [("film-tv", "夜航")])
        self.assertEqual(self.catalog_get(target)[0], 400)
        self.assert_catalog_summary("multi", 2, 3, 200, rejected=11)

    def test_catalog_incomplete_is_not_reported_as_passing(self):
        self.launch(catalog="multi")
        self.views()
        self.assert_page(0, 3, [("film-decoy-a", "夜航"), ("film-decoy-b", "星图")])
        code, summary = self.finish()
        self.assertEqual(code, 1)
        self.assertFalse(summary["passed"])
        self.assertIsNone(summary["terminal_status"])


    def playback_pages(self):
        self.views()
        self.assert_page(0, 3, [("film-decoy-a", "夜航"), ("film-decoy-b", "星图")])
        self.assert_page(2, 3, [("film-tv", "夜航")])

    def source_options(self, path=fixture.METADATA, body=b'{"UserId":"fixture-user-tv"}'):
        return self.exchange("POST", path, body, **self.auth, Accept="application/json",
                             **{"Content-Type": "application/json; charset=utf-8"})

    def assert_versions(self):
        status, _, body = self.source_options()
        self.assertEqual(status, 200)
        metadata = json.loads(body)
        self.assertEqual({k: metadata[k] for k in ("ServerId", "UserId", "ItemId", "PlaySessionId")}, {
            "ServerId": "fixture-server-tv", "UserId": "fixture-user-tv",
            "ItemId": "film-tv", "PlaySessionId": "fixture-session-tv",
        })
        self.assertEqual(
            [(s["Id"], s["Name"], s["Container"], s["Protocol"], s["SupportsDirectPlay"])
             for s in metadata["MediaSources"]],
            [("clip-other", "备用", "mp4", "File", True), ("clip-tv", "标准", "mp4", "File", True)],
        )
        for source in metadata["MediaSources"]:
            self.assertEqual([(s["Type"], s["Codec"], s["IsExternal"]) for s in source["MediaStreams"]],
                             [("Video", "h264", False), ("Audio", "aac", False)])

    def assert_playback_summary(self, *, passed, metadata, ranges, fresh, rejected):
        code, report = self.finish()
        self.assertEqual(code, int(not passed))
        self.assertEqual(report, {"passed": passed, "catalog": "playback", "views": 1, "pages": 2,
                                  "rows": 3, "terminal_status": 200, "rejected": rejected,
                                  "metadata": metadata, "media_ranges": ranges, "fresh_bytes": fresh})

    def resume_progress(self, path=fixture.PROGRESS):
        return self.exchange("GET", path, **self.auth, Accept="application/json",
                             **{"Cache-Control": "no-cache, no-store"})

    def test_resume_mode_binds_exact_progress_and_independent_decoder_bytes(self):
        for scenario in fixture.RESUME_MODES:
            with self.subTest(scenario=scenario):
                self.launch(catalog="playback", verified=True, resume=scenario)
                self.playback_pages()
                self.assert_versions()
                if scenario == "unauthorized":
                    self.assertEqual(self.resume_progress()[0], 401)
                elif scenario != "from-start":
                    status, _, body = self.resume_progress()
                    self.assertEqual(status, 200)
                    progress = json.loads(body)
                    self.assertEqual((progress["Id"], progress["MediaSourceId"]), ("film-tv", "clip-tv"))
                    self.assertEqual(progress["UserData"].get("PlaybackPositionTicks"),
                                     {"continue": 65_000_000, "zero": 0, "outside": 100_000_000}.get(scenario))
                media = scenario in ("continue", "from-start", "outside")
                if media:
                    self.assertEqual(self.verified_probe()[0], 206)
                    self.assertEqual(self.media(0, 31, **{"If-Range": fixture.VERIFIED_ETAG})[0], 206)
                if scenario == "continue":
                    self.assertEqual(self.media(690_000, 690_031, **{"If-Range": fixture.VERIFIED_ETAG})[0], 206)
                code, report = self.finish()
                self.assertEqual(code, 0)
                self.assertEqual((report["resume"], report["metadata"], report["progress"], report["probes"]),
                                 (scenario, 1, int(scenario != "from-start"), int(media)))
                self.assertEqual(report["resume_high_range"], 690_000 if scenario == "continue" else None)
                self.assertTrue(report["passed"])

    def test_resume_rejects_early_duplicate_wrong_selection_and_zero_media(self):
        self.launch(catalog="playback", verified=True, resume="zero")
        self.playback_pages()
        self.assertEqual(self.resume_progress()[0], 400)  # before exact metadata
        self.assert_versions()
        self.assertEqual(self.resume_progress(fixture.PROGRESS.replace("film-tv", "film-decoy-a"))[0], 400)
        self.assertEqual(self.resume_progress()[0], 200)
        self.assertEqual(self.resume_progress()[0], 400)
        self.assertEqual(self.verified_probe()[0], 400)
        code, report = self.finish()
        self.assertEqual(code, 1)
        self.assertEqual((report["progress"], report["media_ranges"], report["probes"], report["rejected"]),
                         (1, 0, 0, 4))
        self.assertFalse(report["passed"])

    def caption(self, path=fixture.CAPTION):
        return self.exchange("GET", path, **self.auth, Accept="text/vtt", Connection="close")

    def test_optional_catalog_caption_keeps_verified_mp4_in_both_fixture_modes(self):
        for mode, expected in (("valid", fixture.CAPTION_VALID), ("malformed", fixture.CAPTION_BAD)):
            with self.subTest(mode=mode):
                self.launch(catalog="playback", verified=True, caption=mode)
                self.playback_pages()
                self.assert_versions()
                self.assertEqual(self.verified_probe()[0], 206)
                status, fields, payload = self.caption()
                self.assertEqual((status, fields["Content-Type"], payload), (200, "text/vtt; charset=utf-8", expected))
                self.assertEqual(self.media(0, 31, **{"If-Range": fixture.VERIFIED_ETAG})[0], 206)
                code, report = self.finish()
                self.assertEqual(code, 0)
                self.assertEqual((report["caption"], report["captions"], report["media_ranges"], report["rejected"]),
                                 (mode, 1, 1, 0))
                self.assertTrue(report["passed"])

    def test_catalog_caption_rejects_wrong_version_and_repeat_without_changing_mp4(self):
        self.launch(catalog="playback", verified=True, caption="valid")
        self.playback_pages()
        self.assert_versions()
        self.assertEqual(self.caption()[0], 400)
        self.assertEqual(self.verified_probe()[0], 206)
        self.assertEqual(self.caption(fixture.CAPTION.replace("clip-tv", "clip-other"))[0], 400)
        self.assertEqual(self.caption()[0], 200)
        self.assertEqual(self.caption()[0], 400)
        self.assertEqual(self.media(0, 31, **{"If-Range": fixture.VERIFIED_ETAG})[0], 206)
        code, report = self.finish()
        self.assertEqual(code, 1)
        self.assertEqual((report["captions"], report["media_ranges"], report["rejected"]), (1, 1, 3))
        self.assertFalse(report["passed"])

    def test_catalog_playback_requires_exact_selected_range_and_counts_unique_bytes(self):
        self.launch(catalog="playback")
        self.playback_pages()
        self.assert_versions()
        sample = fixture.load_sample(fixture.FIXTURE)
        for first, last in [(0, 32_767), (30_000, 40_000), (45_000, 45_001)]:
            self.assert_span(sample, first, last)
        self.assert_playback_summary(passed=True, metadata=1, ranges=3, fresh=40_003, rejected=0)

    def test_catalog_playback_rejects_early_cross_scope_and_replayed_requests(self):
        self.launch(catalog="playback")
        self.views()
        self.assertEqual(self.source_options()[0], 400)
        self.assert_page(0, 3, [("film-decoy-a", "夜航"), ("film-decoy-b", "星图")])
        self.assertEqual(self.source_options()[0], 400)
        self.assertEqual(self.media(0, 31)[0], 400)
        self.assert_page(2, 3, [("film-tv", "夜航")])
        self.assertEqual(self.media(0, 31)[0], 400)
        self.assertEqual(self.source_options(fixture.METADATA.replace(
            "/film-tv/", "/film-decoy-a/"))[0], 400)
        self.assertEqual(self.source_options(fixture.METADATA.replace(
            "AutoOpenLiveStream=false", "AutoOpenLiveStream=true"))[0], 400)
        self.assertEqual(self.source_options(body=b'{"UserId":"wrong-account"}')[0], 400)
        self.assert_versions()
        self.assertEqual(self.source_options()[0], 400)
        self.assertEqual(self.media(0, 31, fixture.STREAM.replace("clip-tv", "clip-other"))[0], 400)
        self.assertEqual(self.media(0, 31, fixture.STREAM.replace("/film-tv/", "/film-decoy-a/"))[0], 400)
        self.assertEqual(self.media(0, 31, **{"X-Emby-Token": "wrong"})[0], 400)
        self.assertEqual(self.media(0, 32_768)[0], 416)
        self.assertEqual(self.media(32_768, 32_799)[0], 400)
        self.assertEqual(self.media(0, 32_767)[0], 206)
        self.assertEqual(self.media(0, 32_767)[0], 400)
        self.assertEqual(self.media(8, 31)[0], 400)
        self.assertEqual(self.exchange("POST", fixture.SEEK)[0], 400)
        self.assertEqual(self.exchange("POST", fixture.PREFIX + "/Sessions/Playing/Stopped")[0], 400)
        self.assert_playback_summary(passed=False, metadata=1, ranges=1, fresh=32_768, rejected=17)

    def test_catalog_playback_does_not_pass_with_only_browse_or_metadata(self):
        for sent_metadata in (False, True):
            with self.subTest(sent_metadata=sent_metadata):
                self.launch(catalog="playback")
                self.playback_pages()
                if sent_metadata:
                    self.assert_versions()
                self.assert_playback_summary(passed=False, metadata=int(sent_metadata), ranges=0,
                                             fresh=0, rejected=0)


if __name__ == "__main__":
    unittest.main()
