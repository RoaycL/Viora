#include "aggregation-groups.hpp"

#include <chrono>
#include <iostream>
#include <random>
#include <stdexcept>

using namespace viora::aggregation;
using Frames = std::vector<Snapshot>;
using Rows = std::vector<Row>;
using Ends = std::vector<Index>;

// Mirror groupTitles at a7de479: first match by key, then group insertion order,
// then any copy. The original Dart List.contains is an ordered linear scan.
static Snapshot regroup(const Rows& rows, Index end, Index limit) {
  Snapshot groups;
  std::unordered_map<std::string, std::vector<Index>> buckets;
  std::vector<std::unordered_set<std::string>> seen;
  for (Index i = 0; i < end; ++i) {
    const auto keys = matchKeys(rows[i]);
    Index group = groups.size();
    for (const auto& key : keys) {
      for (Index g : buckets[key]) {
        if (std::any_of(groups[g].begin(), groups[g].end(),
                        [&](Index k) { return sameTitle(rows[k], rows[i]); })) {
          group = g;
          break;
        }
      }
      if (group < groups.size()) break;
    }
    if (group == groups.size()) {
      groups.emplace_back();
      seen.emplace_back();
    }
    if (!seen[group].insert(rows[i].copyKey).second) continue;
    groups[group].push_back(i);
    for (const auto& key : keys) {
      auto& list = buckets[key];
      if (std::find(list.begin(), list.end(), group) == list.end()) list.push_back(group);
    }
  }
  groups.resize(std::min(groups.size(), limit));
  return groups;
}

static Frames run(const Rows& rows, const Ends& ends, Index limit, bool incremental) {
  Groups state(rows);
  Frames frames;
  for (Index end : ends) {
    if (incremental) {
      frames.push_back(state.through(end, limit));
    } else {
      frames.push_back(regroup(rows, end, limit));
    }
  }
  return frames;
}

static void check(const Rows& rows, const Ends& ends, Index limit) {
  if (run(rows, ends, limit, false) != run(rows, ends, limit, true))
    throw std::runtime_error("ordered snapshot mismatch");
}

static void test() {
  // A late weak member changes eligibility of an earlier alias. TMDB takes
  // priority over same name. An earlier frame must not acquire later copies.
  const Rows bridge = {
      {"s/0", 0, "A", 2020, {"1", "i", ""}},
      {"s/1", 0, "B", 2020, {"", "i", ""}},
      {"s/2", 0, "A", 2020, {"2", "i", ""}},
      {"s/2", 0, "A", 2020, {"2", "i", ""}},
      {"s/3", 1, "A", 2020, {"2", "i", ""}},
      {"s/4", 0, "B", 2022, {"", "", ""}},
  };
  const Frames expected = {{{0}}, {{0, 1}}, {{0, 1, 2}, {4}, {5}}};
  if (run(bridge, {1, 2, 6}, 120, true) != expected) throw std::runtime_error("bridge/alias failure");
  check(bridge, {0, 1, 2, 3, 4, 5, 6}, 120);
  Groups rejected(bridge);
  rejected.through(3);
  for (Index invalid : {2, 7}) {
    try {
      rejected.through(invalid);
      throw std::runtime_error("invalid prefix accepted");
    } catch (const std::out_of_range&) {}
  }
  std::mt19937 rng(1077);
  for (int n = 0; n < 1000; ++n) {
    Rows rows;
    auto id = [&]() { return rng() % 3 == 0 ? "" : std::to_string(rng() % 7); };
    for (int i = 0; i < 48; ++i) {
      Row r{std::to_string(rng() % 30), int(rng() % 2), std::to_string(rng() % 7),
            int(2017 + rng() % 7), {id(), id(), id()}};
      if (rng() % 4 == 0) r.year.reset();
      if (i < n % 49) r.ids[0] = std::to_string(rng() % 8);
      rows.push_back(r);
    }
    check(rows, {0, 1, 4, 18, 18, 48}, n % 2 == 0 ? 48 : rng() % 12);
  }
  std::cout << "PASS: bridge, duplicate, kind, year and 1000 seeded snapshot sequences\n";
}

static void bench(const char* name, const Rows& rows, const Ends& ends) {
  check(rows, ends, 120);
  std::array<std::vector<double>, 2> ms;
  using Clock = std::chrono::steady_clock;
  for (int round = 0; round < 11; ++round) {
    for (int step = 0; step < 2; ++step) {
      const int which = (round + step) % 2;
      const auto start = Clock::now();
      const auto output = run(rows, ends, 120, which == 1);
      const auto stop = Clock::now();
      if (output.size() != ends.size()) throw std::runtime_error("missing frame");
      ms[which].push_back(std::chrono::duration<double, std::milli>(stop - start).count());
    }
  }
  for (auto& samples : ms) std::sort(samples.begin(), samples.end());
  std::cout << name << " rows=" << rows.size() << " frames=" << ends.size()
            << " median_ms=" << ms[0][5] << "->" << ms[1][5]
            << " speedup=" << ms[0][5] / ms[1][5] << " p95_ms=" << ms[0].back()
            << "->" << ms[1].back() << '\n';
}

int main() {
  test();
  Ends arrivals{100};
  for (Index n = 120; n <= 420; n += 20) arrivals.push_back(n);
  Rows rows;
  for (Index i = 0; i < 420; ++i) {
    auto id = std::to_string(i);
    rows.push_back({"s/" + id, 0, "title" + id, 2024, {id, "", ""}});
  }
  bench("distinct-batched", rows, {100, 420});
  bench("distinct-staggered", rows, arrivals);
  for (auto& r : rows) r.title = "same";
  bench("collision-staggered", rows, arrivals);
  for (Index i = 0; i < 420; i += 7) rows[i].ids[0].clear();
  bench("mixed-missing-id", rows, arrivals);
  rows.clear();
  for (Index i = 0; i < 5000; ++i) {
    auto id = std::to_string(i);
    rows.push_back({"s/" + id, 0, "same", 2024, {id, "", ""}});
  }
  bench("collision-stress", rows, {rows.size()});
  for (Index i = 5000; i < 10000; ++i) {
    auto id = std::to_string(i);
    rows.push_back({"s/" + id, 0, "same", 2024, {id, "", ""}});
  }
  bench("collision-stress", rows, {rows.size()});
}
