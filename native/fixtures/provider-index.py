"""Offline full-index commit oracle for Windows and TV fixtures, not a network client."""
import json
from pathlib import Path
import unittest


def require(condition, error="invalidResponse"):
    if not condition:
        raise ValueError(error)


def full_index(case):
    """Return a replacement only after proving completeness. Never mutate the old index."""
    if case.get("generation", 0) != case.get("activeGeneration", 0):
        return "cancelled", None
    provider = case["provider"]
    ids = {}
    expected = None
    try:
        require(bool(case["pages"]), "incomplete")
        if provider == "plex":
            # The Plex fixtures represent one whole response per section, in count order.
            counts = [r["MediaContainer"].get("totalSize") for r in case["counts"]]
            require(len(counts) == len(case["pages"]), "incomplete")
            for count in counts:
                require(count is not None, "incomplete")
                require(type(count) is int and count >= 0)
            expected = sum(counts)
        for i, page in enumerate(case["pages"]):
            if "failure" in page:
                return page["failure"], None
            if provider == "plex":
                rows, key, total = page["MediaContainer"]["Metadata"], "ratingKey", expected
                require(isinstance(rows, list))
                require(len(rows) == counts[i], "incomplete")
            elif provider == "fnos":
                require(type(page["code"]) is int)
                require(page["code"] == 0, "providerError")
                data = page["data"]
                rows, key, total = data["list"], "guid", data.get("total")
            else:
                require(provider in ("emby", "jellyfin"))
                rows, key, total = page["Items"], "Id", page.get("TotalRecordCount")
            require(isinstance(rows, list))
            if total is not None:
                require(type(total) is int and total >= 0)
                require(expected is None or total == expected, "incomplete")
                expected = total
            for row in rows:
                item = row[key]
                require(isinstance(item, str) and item.strip())
                require(item not in ids, "incomplete")
                ids[item] = None
            if provider != "plex" and not rows:
                require(i == len(case["pages"]) - 1, "incomplete")
        # Unknown totals require an explicitly empty final page, not a short page.
        complete = (len(ids) == expected) if expected is not None else not rows
        require(complete, "incomplete")
    except (KeyError, TypeError, AttributeError):
        return "invalidResponse", None
    except ValueError as e:
        return str(e), None
    return "complete", list(ids)


class FullIndexContract(unittest.TestCase):
    def test_replacement(self):
        for case in json.loads(Path(__file__).with_suffix(".json").read_text(encoding="utf-8")):
            with self.subTest(case=case["name"]):
                self.assertEqual(full_index(case), (case["expect"], case.get("ids")))


if __name__ == "__main__":
    unittest.main()
