#pragma once

#include <algorithm>
#include <array>
#include <cstddef>
#include <cstdint>
#include <optional>
#include <string>
#include <stdexcept>
#include <unordered_map>
#include <unordered_set>
#include <utility>
#include <vector>

namespace viora::aggregation {
using Index = std::size_t;
using Snapshot = std::vector<std::vector<Index>>;

// Inputs are already visibility-filtered. Provider IDs are trimmed, empty for
// missing, in TMDB / IMDb / TVDB order. Title normalization is upstream.
struct Row {
  std::string copyKey;
  int kind;
  std::string title;
  std::optional<int> year;
  std::array<std::string, 3> ids;
};

inline bool sameTitle(const Row& a, const Row& b) {
  if (a.kind != b.kind) return false;
  for (Index i = 0; i < a.ids.size(); ++i) {
    if (!a.ids[i].empty() && !b.ids[i].empty()) return a.ids[i] == b.ids[i];
  }
  if (a.title != b.title) return false;
  if (!a.year || !b.year) return true;
  const auto delta = static_cast<std::int64_t>(*a.year) - *b.year;
  return -1 <= delta && delta <= 1;
}

inline std::vector<std::string> matchKeys(const Row& row) {
  std::vector<std::string> keys;
  const std::string kind = std::to_string(row.kind) + ":";
  for (Index i = 0; i < row.ids.size(); ++i) {
    if (!row.ids[i].empty()) keys.push_back("tiv"[i] + kind + row.ids[i]);
  }
  keys.push_back("n" + kind + row.title);
  return keys;
}

// One instance per search generation. Caller owns the append-only input and
// publishes monotone prefixes in arrival order. Snapshots never alias live groups.
class Groups {
  struct Group {
    std::vector<Index> copies;
    std::unordered_set<std::string> seen;
    std::unordered_set<std::string> keys;
    bool missingTmdb = false;
  };
  struct Bucket {
    std::vector<Index> ordered;
    bool hasMissingTmdb = false;
  };

  const std::vector<Row>& rows;
  Index next = 0;
  std::vector<Group> groups;
  std::unordered_map<std::string, Bucket> byKey;
  std::unordered_map<std::string, Index> byTmdb;
  std::vector<std::pair<Index, Index>> accepted;
  bool direct = true;

  Index find(const Row& row, const std::vector<std::string>& keys) const {
    for (const auto& key : keys) {
      const auto hit = byKey.find(key);
      if (hit == byKey.end()) continue;
      const auto& bucket = hit->second;
      // A shared TMDB ID always wins. After a TMDB miss no fully identified
      // group can match a lower-priority key, even with the same title.
      if (key.front() == 't') return bucket.ordered.front();
      if (!row.ids[0].empty() && !bucket.hasMissingTmdb) continue;
      for (Index g : bucket.ordered) {
        if (!row.ids[0].empty() && !groups[g].missingTmdb) continue;
        for (Index copy : groups[g].copies) {
          if (sameTitle(rows[copy], row)) return g;
        }
      }
    }
    return groups.size();
  }

  bool record(Index index, Index g) {
    if (g == groups.size()) groups.emplace_back();
    auto& group = groups[g];
    if (group.copies.size() == 1) group.seen.emplace(rows[group.copies.front()].copyKey);
    if (!group.copies.empty() && !group.seen.emplace(rows[index].copyKey).second) return false;
    group.copies.push_back(index);
    return true;
  }

  void indexKeys(Index g, const Row& row, const std::vector<std::string>& keys) {
    auto& group = groups[g];
    // A new weak copy can affect even the group's earlier alias keys.
    if (!group.missingTmdb && row.ids[0].empty()) {
      group.missingTmdb = true;
      for (const auto& key : group.keys) byKey.at(key).hasMissingTmdb = true;
    }
    for (const auto& key : keys) {
      if (!group.keys.insert(key).second) continue;
      auto& bucket = byKey[key];
      bucket.ordered.push_back(g);
      if (group.missingTmdb) bucket.hasMissingTmdb = true;
    }
  }

  void append(Index index) {
    const auto& row = rows.at(index);
    if (direct && !row.ids[0].empty()) {
      // With TMDB on every row, lower-priority keys can never affect grouping.
      const auto key = std::to_string(row.kind) + ":" + row.ids[0];
      const Index g = byTmdb.try_emplace(key, groups.size()).first->second;
      if (record(index, g)) accepted.emplace_back(index, g);
      return;
    }
    if (direct) {
      // Only materialize fallback keys when needed. Preserve the original
      // arrival order of each alias, not merely the group's creation order.
      for (auto [i, g] : accepted) indexKeys(g, rows[i], matchKeys(rows[i]));
      accepted.clear();
      byTmdb.clear();
      direct = false;
    }
    const auto keys = matchKeys(row);
    const Index g = find(row, keys);
    if (record(index, g)) indexKeys(g, row, keys);
  }

 public:
  explicit Groups(const std::vector<Row>& input) : rows(input) {}
  Groups(std::vector<Row>&&) = delete;

  Snapshot through(Index end, Index limit = 120) {
    if (end < next || end > rows.size())
      throw std::out_of_range("through: expected a non-decreasing prefix within this search");
    for (; next < end; ++next) append(next);
    Snapshot result;
    result.reserve(std::min(groups.size(), limit));
    for (Index g = 0; g < std::min(groups.size(), limit); ++g) result.push_back(groups[g].copies);
    return result;
  }
};
}  // namespace viora::aggregation
