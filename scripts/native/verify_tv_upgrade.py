#!/usr/bin/env python3
"""Compare recorded Android TV preview APK metadata, not the APKs themselves."""
from __future__ import annotations

import argparse
import json
from pathlib import Path
import re
import sys

PREVIEW_APPLICATION_ID = "com.viora.nativeplayer.tv"
MAX_METADATA_BYTES = 16 * 1024
MAX_VERSION_CODE = (1 << 31) - 1
SHA256 = re.compile(r"[0-9a-fA-F]{64}")


def unique_object(pairs: list[tuple[str, object]]) -> dict[str, object]:
    record: dict[str, object] = {}
    for key, value in pairs:
        if key in record:
            raise ValueError("Metadata contains duplicate JSON fields.")
        record[key] = value
    return record


def read_preview(path: Path) -> tuple[int, frozenset[str]]:
    with path.open("rb") as source:
        data = source.read(MAX_METADATA_BYTES + 1)
    if len(data) > MAX_METADATA_BYTES:
        raise ValueError("Metadata exceeds 16 KiB.")
    try:
        record = json.loads(data.decode("utf-8"), object_pairs_hook=unique_object)
    except (UnicodeError, json.JSONDecodeError, RecursionError) as error:
        raise ValueError("Metadata must be a UTF-8 JSON object.") from error
    if not isinstance(record, dict) or record.keys() != {"application_id", "version_code", "signer_sha256"}:
        raise ValueError("Metadata must contain exactly application_id, version_code and signer_sha256.")

    return preview_version(record["application_id"], record["version_code"]), signer_set(record["signer_sha256"])


def preview_version(app_id: object, code: object) -> int:
    if app_id != PREVIEW_APPLICATION_ID:
        raise ValueError(f"Expected the preview application ID {PREVIEW_APPLICATION_ID}, not a stable or other package.")
    if type(code) is not int or not 1 <= code <= MAX_VERSION_CODE:
        raise ValueError(f"version_code must be an integer from 1 to {MAX_VERSION_CODE}.")
    return code


def signer_set(signers: object) -> frozenset[str]:
    if not isinstance(signers, list) or not signers or any(
        not isinstance(signer, str) or SHA256.fullmatch(signer) is None for signer in signers
    ):
        raise ValueError("signer_sha256 must be a nonempty list of 64-digit SHA-256 certificate fingerprints.")
    normalized = frozenset(signer.lower() for signer in signers)
    if len(normalized) != len(signers):
        raise ValueError("signer_sha256 contains a duplicate fingerprint.")
    return normalized


def check_upgrade(installed: tuple[int, frozenset[str]], candidate: tuple[int, frozenset[str]]) -> None:
    old_version, old_signers = installed
    new_version, new_signers = candidate
    if new_signers != old_signers:
        raise ValueError("Candidate preview signer set differs from the installed preview; use the same signer set.")
    if new_version <= old_version:
        raise ValueError(f"Candidate preview version code {new_version} must be greater than {old_version}.")


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("installed", type=Path, help="metadata JSON for the installed preview")
    parser.add_argument("candidate", type=Path, help="metadata JSON for the candidate preview")
    options = parser.parse_args()
    records = []
    for label, path in (("Installed preview", options.installed), ("Candidate preview", options.candidate)):
        try:
            records.append(read_preview(path))
        except OSError:
            print(f"{label}: unable to read metadata file.", file=sys.stderr)
            return 1
        except ValueError as error:
            print(f"{label}: {error}", file=sys.stderr)
            return 1

    try:
        check_upgrade(*records)
    except ValueError as error:
        print(error, file=sys.stderr)
        return 1
    print(f"Recorded TV preview metadata is compatible: version code {records[0][0]} -> {records[1][0]}.")
    print("This does not verify APK signatures or perform an upgrade.")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
