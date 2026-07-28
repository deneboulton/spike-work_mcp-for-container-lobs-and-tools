using Xunit;

// Whole hosts, one at a time. Every test here builds and starts the real composition root, and
// several of them assert on wall-clock budgets ("the healthy agent answered inside its deadline")
// while another agent is deliberately flooding the bridge. Running two such hosts concurrently on
// the same machine would make one test's load another test's latency — the exact confusion this
// suite exists to rule out. Slower, and worth it: a flaky chaos test is worse than no chaos test,
// because it teaches people to ignore red.
[assembly: CollectionBehavior(DisableTestParallelization = true)]
