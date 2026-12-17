#!/usr/bin/env python3
"""One Debug TV emulator session against synthetic HTTPS. Linux CI only."""
from __future__ import annotations

import argparse
import base64
from datetime import datetime, timedelta, timezone
import gzip
import hashlib
import http.server
import io
import json
from pathlib import Path
import re
import signal
import ssl
import struct
import subprocess
import sys
import tempfile
import zlib

LOOPBACK = "127.0.0.1"
FIXTURE = Path(__file__).resolve().parents[2] / "native/fixtures/https-range-sample.mp4.gz.b64"
TOTAL = 847_742
DIGEST = "89b0337447d4cc322e6bc0debf18370a2856cbaa79fddab2ae4415c8b6dcb005"
ENCODED_LIMIT = 96 * 1024
MAX_RANGES = 96
CATALOG_WINDOW = 32_768
SEEK_FLOOR = 650_000
ETAG = '"viora-media-v1"'
VERIFIED_ETAG = '"tv-verified,opaque!V2"'
# ISO BMFF top-level free box (24 bytes). Original media, track tables,
# sample data and their offsets are unchanged. Keeps old fixture byte exact.
VERIFIED_TAIL = struct.pack(">I4s16s", 24, b"free", b"Viora-fixture-v2")
PREFIX = "/fixture/emby"
PUBLIC = PREFIX + "/System/Info/Public"
LOGIN = PREFIX + "/Users/AuthenticateByName"
METADATA = PREFIX + "/Items/film-tv/PlaybackInfo?UserId=fixture-user-tv&IsPlayback=false&AutoOpenLiveStream=false"
STREAM = PREFIX + "/Videos/film-tv/stream.mp4?Static=true&MediaSourceId=clip-tv"
CAPTION = PREFIX + "/Videos/film-tv/clip-tv/Subtitles/2/Stream.vtt"
CAPTION_MODES = ("valid", "malformed")
CAPTION_VALID = b"WEBVTT\n\n00:00:00.000 --> 00:00:07.000\nTV provider caption\n\n"
CAPTION_BAD = CAPTION_VALID + b"STYLE\n::cue { color: red; }\n\n"
SEEK = "/fixture/test/seek"
IDENTITY = 'MediaBrowser Client="Viora", Device="TV", DeviceId="fixture-tv-decoder", Version="1"'
TOKEN = "fixture-tv-token"
SERVER_ID = "fixture-server-tv"
USER = "fixture-user-tv"
CATALOG_MODES = ("multi", "empty", "failure", "playback")
VIEWS = PREFIX + f"/Users/{USER}/Views"
PROGRESS = PREFIX + f"/Users/{USER}/Items/film-tv?Fields=UserData,UserDataPlayCount,UserDataLastPlayedDate"
RESUME_MODES = ("continue", "from-start", "zero", "unknown", "outside", "unauthorized")
RANGE = re.compile(r"bytes=(0|[1-9][0-9]{0,5})-(0|[1-9][0-9]{0,5})")


def catalog_items(offset):
    # Mirror the Emby query built by Rust's viora_items_target_v1. A wrong
    # scope, parameter order, cursor, limit or unsupported rating fails closed.
    return (f"{PREFIX}/Users/{USER}/Items?ParentId=films&Recursive=true&IncludeItemTypes=Movie,Series"
            f"&StartIndex={offset}&Limit=100&EnableTotalRecordCount=true"
            "&SortBy=DateCreated,SortName&SortOrder=Descending"
            "&Fields=ProductionYear,PremiereDate,ProviderIds,Overview,Genres,CommunityRating,"
            "OfficialRating,DateCreated,ChildCount,OriginalTitle,CriticRating,"
            "UserData,UserDataPlayCount,UserDataLastPlayedDate"
            "&EnableImageTypes=Primary,Backdrop,Thumb,Logo&ImageTypeLimit=1")


def source(identifier, name=None):
    result = {"Id": identifier, "Container": "mp4", "Protocol": "File", "SupportsDirectPlay": True,
              "MediaStreams": [{"Type": "Video", "Codec": "h264", "IsExternal": False},
                               {"Type": "Audio", "Codec": "aac", "IsExternal": False}]}
    if name is not None:
        result["Name"] = name
    return result


def metadata(*sources):
    return {"ServerId": SERVER_ID, "UserId": USER, "ItemId": "film-tv",
            "PlaySessionId": "fixture-session-tv", "MediaSources": list(sources)}


def load_sample(path):
    with path.open("rb") as file:
        data = file.read(ENCODED_LIMIT + 1)
    if len(data) > ENCODED_LIMIT:
        raise ValueError("encoded fixture too large")
    packed = base64.b64decode(b"".join(data.split()), validate=True)
    with gzip.GzipFile(fileobj=io.BytesIO(packed)) as source:
        sample = source.read(TOTAL + 1)
    if len(sample) != TOTAL or hashlib.sha256(sample).hexdigest() != DIGEST:
        raise ValueError("fixture digest or size mismatch")
    return sample


FIXTURE_CA_CONFIG = """\
[ fixture ]
database = index
serial = serial
new_certs_dir = .
default_md = sha256
policy = fixture_subject
[ fixture_subject ]
commonName = supplied
[ root ]
basicConstraints = critical,CA:TRUE,pathlen:0
keyUsage = critical,keyCertSign
subjectKeyIdentifier = hash
[ leaf ]
basicConstraints = critical,CA:FALSE
keyUsage = critical,digitalSignature
extendedKeyUsage = serverAuth
subjectAltName = IP:127.0.0.1
subjectKeyIdentifier = hash
authorityKeyIdentifier = keyid:always
"""


def fixture_tls(directory):
    def openssl(*args):
        subprocess.run(["openssl", *args], cwd=directory, timeout=8, check=True,
                       stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)

    # The emulator clock can be slightly behind the runner at startup. Give
    # this private per-process CA and leaf a bounded common validity interval;
    # no global trust, verification exception or device clock change.
    now = datetime.now(timezone.utc)
    validity = ("-startdate", (now - timedelta(minutes=2)).strftime("%Y%m%d%H%M%SZ"),
                "-enddate", (now + timedelta(hours=1)).strftime("%Y%m%d%H%M%SZ"))
    (directory / "fixture-ca.cnf").write_text(FIXTURE_CA_CONFIG, encoding="ascii")
    (directory / "index").touch()
    (directory / "serial").write_text("01\\n", encoding="ascii")
    for role in ("root", "leaf"):
        openssl("req", "-new", "-newkey", "ec", "-pkeyopt", "ec_paramgen_curve:P-256", "-nodes",
                "-subj", f"/CN=Viora synthetic TV {role}", "-keyout", f"{role}.key", "-out", f"{role}.csr")
        signer = ("-selfsign",) if role == "root" else ("-cert", "root.pem")
        openssl("ca", "-batch", "-notext", "-config", "fixture-ca.cnf", "-name", "fixture",
                "-keyfile", "root.key", *signer, *validity, "-extensions", role,
                "-in", f"{role}.csr", "-out", f"{role}.pem")
    context = ssl.SSLContext(ssl.PROTOCOL_TLS_SERVER)
    context.minimum_version = ssl.TLSVersion.TLSv1_2
    context.load_cert_chain(directory / "leaf.pem", directory / "leaf.key")
    cert = ssl.PEM_cert_to_DER_cert((directory / "root.pem").read_text(encoding="ascii"))
    return context, base64.b64encode(cert).decode("ascii")


def tls_category(reason):
    # Some clients send only a generic certificate alert when hostname
    # validation fails. Do not infer the client's exact verifier reason.
    if reason in {"SSLV3_ALERT_CERTIFICATE_EXPIRED", "TLSV1_ALERT_CERTIFICATE_EXPIRED"}:
        return "validity"
    if reason in {"UNSUPPORTED_PROTOCOL", "WRONG_VERSION_NUMBER", "TLSV1_ALERT_PROTOCOL_VERSION",
                  "NO_SHARED_CIPHER", "NO_SUITABLE_SIGNATURE_ALGORITHM", "HTTP_REQUEST"}:
        return "protocol"
    if reason in {"SSLV3_ALERT_BAD_CERTIFICATE", "SSLV3_ALERT_CERTIFICATE_UNKNOWN",
                  "SSLV3_ALERT_UNSUPPORTED_CERTIFICATE", "TLSV1_ALERT_UNKNOWN_CA"}:
        return "peer_certificate"
    return "other"


class Host(http.server.HTTPServer):
    allow_reuse_address = False
    timeout = 0.2

    def __init__(self, context, sample, device_port, handler=None, verified=False):
        super().__init__((LOOPBACK, 0), Request if handler is None else handler)
        self.context = context
        self.verified = verified
        self.sample = sample + VERIFIED_TAIL if verified else sample
        self.total = len(self.sample) if self.sample is not None else TOTAL
        self.etag = VERIFIED_ETAG if verified else ETAG
        self.probes = 0
        self.authority = f"{LOOPBACK}:{device_port or self.server_port}"
        self.phase = 0
        self.before = []
        self.marker = False
        self.after = 0
        self.seek_offset = None
        self.rejected = 0
        self.tls_alerts = {}

    def get_request(self):
        conn, address = super().get_request()
        try:
            conn.settimeout(3)
            return self.context.wrap_socket(conn, server_side=True), address
        except ssl.SSLError as error:
            category = tls_category(error.reason)
            self.tls_alerts[category] = min(self.tls_alerts.get(category, 0) + 1, MAX_RANGES)
            conn.close()
            raise
        except BaseException:
            conn.close()
            raise

    def handle_error(self, request, client_address):
        self.reject()

    def reject(self):
        self.rejected = min(self.rejected + 1, MAX_RANGES)

    def summary(self, stopped):
        report = {"passed": stopped and self.phase == 3 and self.marker
                  and self.seek_offset is not None and not self.rejected,
                  "metadata_complete": self.phase == 3, "seek_marked": self.marker,
                  "pre_seek_ranges": len(self.before), "post_seek_ranges": self.after,
                  "seek_offset": self.seek_offset, "rejected": self.rejected}
        return self.verified_summary(report)

    def verified_summary(self, report):
        if self.verified:
            report.update(verified=True, probes=self.probes, representation_size=self.total)
            report["passed"] = report["passed"] and self.probes == 1
        return report


class Request(http.server.BaseHTTPRequestHandler):
    protocol_version = "HTTP/1.1"

    def log_message(self, *args):
        pass  # Never log headers, request targets or bodies.

    def send_error(self, code, *args, **kwargs):
        self.server.reject()
        self.reply(code)

    def handle_expect_100(self):
        self.send_error(417)
        return False

    def do_GET(self):
        self.dispatch()

    def do_POST(self):
        self.dispatch()

    def single(self, name, expected):
        values = self.headers.get_all(name)
        return values == (None if expected is None else [expected])

    def exact_body(self, body):
        if not body:
            return self.single("Content-Length", None) or self.single("Content-Length", "0")
        return (self.single("Content-Type", "application/json; charset=utf-8")
                and self.single("Content-Length", str(len(body))) and self.rfile.read(len(body)) == body)

    def reply(self, code, body=b"", fields=()):
        self.close_connection = True
        self.send_response_only(code)
        self.send_header("Connection", "close")
        if code != 204:
            self.send_header("Content-Length", str(len(body)))
        for name, value in fields:
            self.send_header(name, value)
        self.end_headers()
        if body:
            self.wfile.write(body)

    def payload(self, data):
        self.reply(200, json.dumps(data, separators=(",", ":")).encode(), (
            ("Content-Type", "application/json; charset=utf-8"),
            ("Set-Cookie", "fixture-only=1; Secure; Path=/"),
        ))

    def valid_envelope(self):
        return (self.requestline == f"{self.command} {self.path} HTTP/1.1"
                and self.single("Host", self.server.authority)
                and not any(self.headers.get_all(h) for h in ("Authorization", "Cookie", "Transfer-Encoding"))
                and not (self.server.verified and self.headers.get_all("Icy-MetaData")))

    def authorized(self, token, accept):
        auth = IDENTITY if token is None else f'{IDENTITY}, Token="{token}"'
        return (self.single("X-Emby-Authorization", auth) and self.single("X-Emby-Token", token)
                and self.single("Accept-Encoding", "identity") and self.single("Accept", accept))

    def dispatch(self):
        state = self.server
        if not self.valid_envelope():
            return self.send_error(400)

        if self.path == SEEK and self.command == "POST":
            if (state.phase != 3 or not state.before or state.marker or not self.exact_body(b"")
                    or any(self.headers.get_all(h) for h in ("X-Emby-Authorization", "X-Emby-Token", "Range"))):
                return self.send_error(400)
            self.reply(204)
            state.marker = True
            return

        token = TOKEN if self.path in (METADATA, STREAM) else None
        if not self.authorized(token, "video/mp4" if self.path == STREAM else "application/json"):
            return self.send_error(400)
        if self.path == STREAM and self.command == "GET" and state.phase == 3:
            self.stream()
            return
        if not (self.single("Range", None) and self.single("If-Range", None)):
            return self.send_error(400)

        step = self.command, self.path, state.phase
        if step == ("GET", PUBLIC, 0) and self.exact_body(b""):
            self.payload({"ProductName": "Emby Server", "Id": SERVER_ID})
        elif step == ("POST", LOGIN, 1) and self.exact_body(b'{"Username":"fixture-user-tv","Pw":"fixture-password-tv"}'):
            self.payload({"ServerId": SERVER_ID, "User": {"Id": USER, "Name": USER}, "AccessToken": TOKEN})
        elif step == ("POST", METADATA, 2) and self.exact_body(b'{"UserId":"fixture-user-tv"}'):
            self.payload(metadata(source("clip-tv")))
        else:
            return self.send_error(400)
        state.phase += 1

    def verified_probe(self):
        state = self.server
        if not state.verified or state.probes:
            return False
        if (not self.single("Range", "bytes=0-0") or not self.single("If-Range", None)
                or not self.single("Connection", "close") or not self.exact_body(b"")):
            self.send_error(400)
        else:
            # Do not enter the decode/seek ledger with bootstrap bytes.
            self.reply_range(0, 0)
            state.probes = 1
        return True

    def range_bounds(self, max_bytes, consumed):
        state = self.server
        value = self.headers.get_all("Range") or []
        match = RANGE.fullmatch(value[0]) if len(value) == 1 else None
        if (not match or not self.single("If-Range", state.etag) or not self.single("Connection", "close")
                or not self.exact_body(b"") or consumed >= MAX_RANGES):
            return self.send_error(400)
        first, last = map(int, match.groups())
        if not (0 <= first <= last < state.total and last - first < max_bytes):
            return self.send_error(416)
        if state.verified and not consumed and (first != 0 or last == first):
            return self.send_error(400)
        return first, last

    def reply_range(self, first, last):
        state = self.server
        self.reply(206, state.sample[first:last + 1], (
            ("Content-Range", f"bytes {first}-{last}/{state.total}"),
            ("ETag", state.etag), ("Content-Type", "video/mp4"),
        ))

    def stream(self):
        state = self.server
        if self.verified_probe():
            return
        bounds = self.range_bounds(65_536, len(state.before) + state.after)
        if bounds is None:
            return
        first, last = bounds
        if not state.before and first != 0:
            return self.send_error(400)
        self.reply_range(first, last)
        if not state.marker:
            state.before.append((first, last))
        else:
            state.after += 1
            if state.seek_offset is None and first >= SEEK_FLOOR:
                # Do not let overlap masquerade as a new post-seek response.
                end = last if state.verified else first
                if all(end < a or first > b for a, b in state.before):
                    state.seek_offset = first


class CatalogHost(Host):
    def __init__(self, context, device_port, mode, sample=None, handler=None, verified=False):
        super().__init__(context, sample, device_port, CatalogRequest if handler is None else handler, verified)
        self.mode = mode
        self.targets = [VIEWS, catalog_items(0)]
        if mode != "empty":
            self.targets.append(catalog_items(2))
        self.accepted = 0
        self.rows = 0
        self.terminal_status = None

    def summary(self, stopped):
        return {"passed": stopped and self.accepted == len(self.targets) and not self.rejected,
                "catalog": self.mode, "views": int(self.accepted > 0),
                "pages": max(0, self.accepted - 1), "rows": self.rows,
                "terminal_status": self.terminal_status, "rejected": self.rejected}


class CatalogRequest(Request):
    def dispatch(self):
        if self.path in (PUBLIC, LOGIN):
            return super().dispatch()
        state = self.server
        index = state.accepted
        if (state.phase != 2 or index >= len(state.targets) or self.path != state.targets[index]
                or self.command != "GET" or not self.valid_envelope()
                or not self.authorized(TOKEN, "application/json") or not self.exact_body(b"")
                or any(self.headers.get_all(h) for h in ("Range", "If-Range"))):
            return self.send_error(400)

        scope = {"ServerId": SERVER_ID, "UserId": USER}
        status = 200
        count = 0
        if index == 0:
            self.payload({**scope, "StartIndex": 0, "TotalRecordCount": 1,
                          "Items": [{**scope, "Id": "films", "Name": "测试电影"}]})
        elif state.mode == "failure" and index == 2:
            status = 503
            self.reply(status)
        else:
            scope["ParentId"] = "films"
            empty = state.mode == "empty"
            choices = [] if empty else (
                [("film-decoy-a", "夜航"), ("film-decoy-b", "星图")] if index == 1 else [("film-tv", "夜航")]
            )
            count = len(choices)
            self.payload({**scope, "StartIndex": 0 if index == 1 else 2, "TotalRecordCount": 0 if empty else 3,
                          "Items": [{**scope, "Id": item, "Name": title, "Type": "Movie"} for item, title in choices]})
        state.accepted += 1
        state.rows += count
        if state.accepted == len(state.targets):
            state.terminal_status = status


def merge_span(spans, first, last):
    """Return sorted, nonoverlapping inclusive intervals; callers track at most MAX_RANGES."""
    merged = []
    for a, b in sorted([*spans, (first, last)]):
        if not merged or a > merged[-1][1] + 1:
            merged.append((a, b))
        else:
            merged[-1] = merged[-1][0], max(merged[-1][1], b)
    return merged


class CatalogPlaybackHost(CatalogHost):
    def __init__(self, context, device_port, sample, verified=False, handler=None, caption=None):
        super().__init__(context, device_port, "playback", sample, handler or CatalogPlaybackRequest, verified)
        self.caption = caption
        self.captions = 0
        self.metadata = 0
        self.media_ranges = 0
        self.fresh_bytes = 0
        self.spans = []

    def summary(self, stopped):
        report = super().summary(stopped)
        report.update(metadata=self.metadata, media_ranges=self.media_ranges, fresh_bytes=self.fresh_bytes)
        report["passed"] = report["passed"] and self.metadata == 1 and self.fresh_bytes > 0
        if self.caption:
            report.update(caption=self.caption, captions=self.captions)
            report["passed"] = report["passed"] and self.captions == 1
        return self.verified_summary(report)


class CatalogPlaybackRequest(CatalogRequest):
    def dispatch(self):
        if self.path == CAPTION and self.server.caption:
            state = self.server
            if (self.command != "GET" or state.metadata != 1 or state.probes != 1 or state.captions
                    or state.media_ranges or not self.valid_envelope() or not self.authorized(TOKEN, "text/vtt")
                    or not self.single("Connection", "close") or not self.single("Content-Length", None)
                    or any(self.headers.get_all(h) for h in ("Range", "If-Range"))):
                return self.send_error(400)
            state.captions = 1
            data = CAPTION_VALID if state.caption == "valid" else CAPTION_BAD
            return self.reply(200, data, (("Content-Type", "text/vtt; charset=utf-8"),))
        if self.path not in (METADATA, STREAM):
            return super().dispatch()
        state = self.server
        if (state.accepted != len(state.targets) or not self.valid_envelope()
                or not self.authorized(TOKEN, "application/json" if self.path == METADATA else "video/mp4")):
            return self.send_error(400)

        if self.path == METADATA:
            if (self.command != "POST" or state.metadata
                    or any(self.headers.get_all(h) for h in ("Range", "If-Range"))
                    or not self.exact_body(b'{"UserId":"fixture-user-tv"}')):
                return self.send_error(400)
            self.payload(metadata(source("clip-other", "备用"), source("clip-tv", "标准")))
            state.metadata = 1
            return
        if self.command != "GET" or state.metadata != 1:
            return self.send_error(400)
        if self.verified_probe():
            return
        bounds = self.range_bounds(CATALOG_WINDOW, state.media_ranges)
        if bounds is None:
            return
        first, last = bounds
        if not state.media_ranges and first != 0:
            return self.send_error(400)
        merged = merge_span(state.spans, first, last)
        unique = sum(b - a + 1 for a, b in merged)
        if unique <= state.fresh_bytes:
            return self.send_error(400)
        self.reply_range(first, last)
        state.media_ranges += 1
        state.spans = merged
        state.fresh_bytes = unique


class ResumePlaybackHost(CatalogPlaybackHost):
    def __init__(self, context, device_port, sample, resume):
        super().__init__(context, device_port, sample, verified=True, handler=ResumePlaybackRequest)
        self.resume = resume
        self.progress = 0
        self.progress_status = None
        self.resume_high_range = None

    def summary(self, stopped):
        report = CatalogHost.summary(self, stopped)
        report.update(metadata=self.metadata, media_ranges=self.media_ranges, fresh_bytes=self.fresh_bytes,
                      resume=self.resume, progress=self.progress, progress_status=self.progress_status,
                      resume_high_range=self.resume_high_range, verified=True, probes=self.probes,
                      representation_size=self.total)
        if self.resume in ("continue", "from-start", "outside"):
            media_ok = self.probes == 1 and self.fresh_bytes > 0 and self.media_ranges > 0
            if self.resume == "continue":
                media_ok = media_ok and self.resume_high_range is not None
        else:
            media_ok = self.probes == 0 and self.fresh_bytes == 0 and self.media_ranges == 0
        expected_progress = 0 if self.resume == "from-start" else 1
        expected_status = None if not expected_progress else (401 if self.resume == "unauthorized" else 200)
        report["passed"] = (report["passed"] and self.metadata == 1 and media_ok
                            and self.progress == expected_progress and self.progress_status == expected_status)
        return report


class ResumePlaybackRequest(CatalogPlaybackRequest):
    def dispatch(self):
        state = self.server
        if self.path == PROGRESS:
            if (state.resume == "from-start" or state.metadata != 1 or state.progress or state.probes
                    or self.command != "GET" or not self.valid_envelope() or not self.exact_body(b"")
                    or not self.authorized(TOKEN, "application/json")
                    or not self.single("Cache-Control", "no-cache, no-store")
                    or not self.single("Range", None) or not self.single("If-Range", None)):
                return self.send_error(400)
            state.progress = 1
            if state.resume == "unauthorized":
                state.progress_status = 401
                self.reply(401)
                return
            ticks = {"continue": 65_000_000, "zero": 0, "outside": 100_000_000}.get(state.resume)
            data = {} if ticks is None else {"PlaybackPositionTicks": ticks, "Played": False}
            state.progress_status = 200
            self.payload({"Id": "film-tv", "ServerId": SERVER_ID, "UserId": USER,
                          "MediaSourceId": "clip-tv", "UserData": data})
            return

        if self.path == STREAM:
            if (state.resume not in ("continue", "from-start", "outside")
                    or (state.resume != "from-start" and state.progress_status != 200)):
                return self.send_error(400)
            count = state.media_ranges
            super().dispatch()
            if state.resume == "continue" and state.media_ranges > count:
                first = int(RANGE.fullmatch(self.headers.get("Range", "")).group(1))
                if first >= SEEK_FLOOR and state.resume_high_range is None:
                    state.resume_high_range = first
            return
        super().dispatch()


class Deadline(BaseException):
    pass


def deadline(*_):
    raise Deadline()


class Arguments(argparse.ArgumentParser):
    def error(self, _):
        super().error("expected timeout 1–180, device port 1–65535 or catalog multi/empty/failure/playback; verified requires decoder or catalog playback")


def main():
    parser = Arguments(description=__doc__)
    parser.add_argument("--device-port", type=int, help="original ADB reverse port, default same as the chosen host port")
    parser.add_argument("--timeout", type=int, default=120, help="service deadline in seconds, 1–180 (default 120)")
    parser.add_argument("--catalog", choices=CATALOG_MODES,
                        help="catalog scenario; omit to use the decoder fixture")
    parser.add_argument("--verified", action="store_true", help="one negotiated representation probe before decode")
    parser.add_argument("--resume", choices=RESUME_MODES, help="separate read-only catalog resume scenario")
    parser.add_argument("--caption", choices=CAPTION_MODES, help="separate optional catalog WebVTT scenario")
    args = parser.parse_args()
    if args.caption is not None and (args.catalog != "playback" or not args.verified or args.resume is not None):
        parser.error(None)
    if args.resume is not None and (args.catalog != "playback" or not args.verified):
        parser.error(None)
    if args.verified and args.catalog not in (None, "playback"):
        parser.error(None)
    if not 1 <= args.timeout <= 180 or args.device_port is not None and not 1 <= args.device_port <= 65535:
        parser.error(None)
    stopped = False

    def stop(*_):
        nonlocal stopped
        stopped = True

    signal.signal(signal.SIGTERM, stop)
    signal.signal(signal.SIGINT, stop)
    signal.signal(signal.SIGALRM, deadline)
    try:
        with tempfile.TemporaryDirectory(prefix="viora-tv-https-") as directory:
            context, cert = fixture_tls(Path(directory))
            sample = load_sample(FIXTURE) if args.catalog in (None, "playback") else None
        if args.resume is not None:
            host = ResumePlaybackHost(context, args.device_port, sample, args.resume)
        elif args.catalog == "playback":
            host = CatalogPlaybackHost(context, args.device_port, sample, args.verified, caption=args.caption)
        elif args.catalog:
            host = CatalogHost(context, args.device_port, args.catalog)
        else:
            host = Host(context, sample, args.device_port, verified=args.verified)
        with host as server:
            try:
                signal.setitimer(signal.ITIMER_REAL, args.timeout)
                print(json.dumps({"port": server.server_port, "cert": cert}), flush=True)
                while not stopped:
                    server.handle_request()
            except Deadline:
                stopped = False
            finally:
                signal.setitimer(signal.ITIMER_REAL, 0)
            report = server.summary(stopped)
            if not report["passed"] and server.tls_alerts:
                print("tv_https_tls_alerts=" + json.dumps(server.tls_alerts, sort_keys=True), file=sys.stderr)
            print(json.dumps(report, separators=(",", ":")), flush=True)
            return 0 if report["passed"] else 1
    except (OSError, EOFError, ValueError, zlib.error, subprocess.SubprocessError):
        print("TV synthetic HTTPS host setup failed.", file=sys.stderr)
        return 1


if __name__ == "__main__":
    raise SystemExit(main())
