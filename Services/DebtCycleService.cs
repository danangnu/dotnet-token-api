namespace dotnet_token_api.Services;

using dotnet_token_api.Models;
using Microsoft.EntityFrameworkCore;

public class DebtCycleService
{
    private readonly AppDbContext _db;

    public DebtCycleService(AppDbContext db)
    {
        _db = db;
    }

    // ----------------------------
    // Public DTOs used by the API
    // ----------------------------
    public class DebtEdge
    {
        public int FromUserId { get; set; }
        public int ToUserId { get; set; }
        public decimal Amount { get; set; }
    }

    public class DebtCycleDto
    {
        public List<int> Nodes { get; set; } = new();  // user IDs in order, closed loop (first = last)
        public List<DebtEdge> Edges { get; set; } = new();
        public decimal TotalAmount { get; set; }       // sum of edge amounts in this cycle
    }

    // ---------------------------------------------------
    // 1) Legacy call: read from DB (unfiltered, unsettled)
    //    You can keep this around if other code uses it.
    // ---------------------------------------------------
    public async Task<List<DebtCycleDto>> DetectDebtCycles1Async()
    {
        var edges = await _db.Debts
            .AsNoTracking()
            .Where(d => !d.IsSettled)
            .Select(d => new DebtEdge
            {
                FromUserId = d.FromUserId,
                ToUserId = d.ToUserId,
                Amount = (decimal)d.Amount
            })
            .ToListAsync();

        return DetectCyclesInMemory(edges);
    }

    // ----------------------------------------------------------------
    // 2) New overload: controller passes the already-filtered edge set
    //    (e.g., filtered by Tag, Scope, etc.)
    // ----------------------------------------------------------------
    public Task<List<DebtCycleDto>> DetectDebtCyclesAsync(IList<DebtEdge> edges)
    {
        var result = DetectCyclesInMemory(edges);
        return Task.FromResult(result);
    }

    // ----------------------------------------------------------------
    // Core cycle detection (simple directed graph cycle finder)
    // - Finds simple cycles using DFS
    // - De-duplicates cycles via a canonical signature
    // - Limits cycle length to protect against path explosion
    // ----------------------------------------------------------------
    private List<DebtCycleDto> DetectCyclesInMemory(IEnumerable<DebtEdge> rawEdges, int maxCycleLength = 8)
    {
        var edges = rawEdges
            .GroupBy(e => (e.FromUserId, e.ToUserId))
            // if multiple parallel edges exist, sum them for cycle purposes
            .Select(g => new DebtEdge { FromUserId = g.Key.FromUserId, ToUserId = g.Key.ToUserId, Amount = g.Sum(x => x.Amount) })
            .ToList();

        // Build adjacency list
        var adj = edges
            .GroupBy(e => e.FromUserId)
            .ToDictionary(g => g.Key, g => g.ToList());

        var allNodes = edges.SelectMany(e => new[] { e.FromUserId, e.ToUserId }).Distinct().ToList();

        var seenCycles = new HashSet<string>();
        var found = new List<DebtCycleDto>();

        foreach (var start in allNodes)
        {
            var stack = new List<int>();
            var visitedOnPath = new HashSet<int>();

            void Dfs(int current, int depth)
            {
                if (depth > maxCycleLength) return;

                stack.Add(current);
                visitedOnPath.Add(current);

                if (!adj.TryGetValue(current, out var outs))
                {
                    stack.RemoveAt(stack.Count - 1);
                    visitedOnPath.Remove(current);
                    return;
                }

                foreach (var e in outs)
                {
                    var next = e.ToUserId;

                    // Cycle found: next goes back to start and cycle length >= 2
                    if (next == start && stack.Count >= 2)
                    {
                        var cycleNodes = new List<int>(stack) { start }; // close the loop
                        var cycleEdges = ToEdges(cycleNodes, edges);

                        var signature = CanonicalSignature(cycleNodes);
                        if (seenCycles.Add(signature))
                        {
                            found.Add(new DebtCycleDto
                            {
                                Nodes = cycleNodes,
                                Edges = cycleEdges,
                                TotalAmount = cycleEdges.Sum(x => x.Amount)
                            });
                        }
                        continue;
                    }

                    // Continue DFS if we haven't visited next on this path
                    if (!visitedOnPath.Contains(next))
                    {
                        Dfs(next, depth + 1);
                    }
                }

                // backtrack
                stack.RemoveAt(stack.Count - 1);
                visitedOnPath.Remove(current);
            }

            Dfs(start, 0);
        }

        // Optionally sort cycles by TotalAmount desc, length, etc.
        return found
            .OrderByDescending(c => c.TotalAmount)
            .ThenBy(c => c.Nodes.Count)
            .ToList();
    }

    // Build edge list along a path of nodes (closed: last == first)
    private static List<DebtEdge> ToEdges(List<int> nodes, List<DebtEdge> masterEdges)
    {
        var list = new List<DebtEdge>();
        for (int i = 0; i < nodes.Count - 1; i++)
        {
            var from = nodes[i];
            var to = nodes[i + 1];

            // Find the aggregated edge (we pre-summed duplicates earlier)
            var edge = masterEdges.FirstOrDefault(e => e.FromUserId == from && e.ToUserId == to);
            if (edge != null)
                list.Add(edge);
        }
        return list;
    }

    // Create a canonical signature for a cycle to avoid duplicates
    // - rotate to start at smallest node id
    // - keep direction as-is to distinguish reverse cycles if needed
    private static string CanonicalSignature(List<int> closedCycle)
    {
        // closedCycle: [a, b, c, a]
        // work on the open part [a, b, c]
        var path = closedCycle.Take(closedCycle.Count - 1).ToList();
        if (path.Count == 0) return string.Empty;

        // rotate so the minimal node id is first
        int minVal = path.Min();
        int idx = path.IndexOf(minVal);

        var rotated = path.Skip(idx).Concat(path.Take(idx)).ToList();

        // signature like "a->b->c->a"
        return string.Join("->", rotated) + "->" + rotated[0];
    }

    public async Task<List<OffsetCycleResult>> OffsetDebtCyclesAsync(string? tag = null, int maxCycleLength = 8)
    {
        // 1) Load unsettled debts (optionally by tag)
        var q = _db.Debts.AsQueryable().Where(d => !d.IsSettled);
        if (!string.IsNullOrWhiteSpace(tag))
            q = q.Where(d => d.Remarks == tag);

        // Pull the full entities; we’ll need IDs to update
        var debts = await q
            .OrderBy(d => d.Id)
            .ToListAsync();

        if (debts.Count == 0)
            return new List<OffsetCycleResult>();

        // Build edges for cycle detection (aggregate parallel edges by sum)
        var edgesForDetection = debts
            .GroupBy(d => new { d.FromUserId, d.ToUserId })
            .Select(g => new DebtEdge
            {
                FromUserId = g.Key.FromUserId,
                ToUserId = g.Key.ToUserId,
                Amount = g.Sum(x => (decimal)x.Amount - x.PaidAmount) // current outstanding
            })
            .Where(e => e.Amount > 0)
            .ToList();

        // 2) Find cycles in-memory
        var cycles = DetectCyclesInMemory(edgesForDetection, maxCycleLength);
        if (cycles.Count == 0)
            return new List<OffsetCycleResult>();

        var results = new List<OffsetCycleResult>();
        var now = DateTime.UtcNow;

        using var tx = await _db.Database.BeginTransactionAsync();

        try
        {
            foreach (var cycle in cycles)
            {
                // Outstanding amount on each edge in this cycle (use current DB state)
                var amounts = new List<decimal>();
                foreach (var e in cycle.Edges)
                {
                    var outstanding = debts
                        .Where(d => d.FromUserId == e.FromUserId &&
                                    d.ToUserId == e.ToUserId &&
                                    !d.IsSettled)
                        .Sum(d => (decimal)d.Amount - d.PaidAmount);

                    amounts.Add(outstanding);
                }

                var offset = amounts.Count > 0 ? amounts.Min() : 0m;
                if (offset <= 0) continue;

                var affectedIds = new List<int>();

                // 3) Apply the offset across each edge: subtract "offset" from the debt(s) along that edge
                foreach (var e in cycle.Edges)
                {
                    var remaining = offset;

                    // Get all open debts for this (from -> to), oldest first (or any order you prefer)
                    var chain = debts
                        .Where(d => d.FromUserId == e.FromUserId &&
                                    d.ToUserId == e.ToUserId &&
                                    !d.IsSettled)
                        .OrderBy(d => d.Id)
                        .ToList();

                    foreach (var d in chain)
                    {
                        if (remaining <= 0) break;

                        var open = (decimal)d.Amount - d.PaidAmount;
                        if (open <= 0) continue;

                        var pay = Math.Min(open, remaining);
                        d.PaidAmount += pay;
                        affectedIds.Add(d.Id);

                        // mark settled if fully paid
                        if (d.PaidAmount >= (decimal)d.Amount)
                        {
                            d.IsSettled = true;
                        }

                        // Activity log
                        _db.DebtActivities.Add(new DebtActivity
                        {
                            DebtId = d.Id,
                            Action = "OffsetCycle",
                            Timestamp = now,
                            PerformedBy = "system-offset"  // or current user if you run this from a user action
                        });

                        remaining -= pay;
                    }
                }

                results.Add(new OffsetCycleResult
                {
                    Nodes = cycle.Nodes,
                    OffsetAmount = offset,
                    AffectedDebtIds = affectedIds.Distinct().ToList()
                });
            }

            await _db.SaveChangesAsync();
            await tx.CommitAsync();
        }
        catch
        {
            await tx.RollbackAsync();
            throw;
        }

        return results;
    }
    
    private static List<GraphEdgeDto> BuildEdges(IEnumerable<Debt> debts)
    {
        // Collapse parallel edges (A->B) into one
        var agg = debts
            .Where(d => !d.IsSettled && d.Amount > 0)
            .GroupBy(d => new { d.FromUserId, d.ToUserId })
            .Select(g => new GraphEdgeDto
            {
                FromUserId = g.Key.FromUserId,
                ToUserId = g.Key.ToUserId,
                Amount = g.Sum(x => (decimal)x.Amount),
                IsSettled = false
            })
            .ToList();

        // Also cancel opposite flows into net flow
        var dict = new Dictionary<(int,int), decimal>();
        foreach (var e in agg)
        {
            var key = (e.FromUserId, e.ToUserId);
            var rev = (e.ToUserId, e.FromUserId);
            var amt = e.Amount;

            if (dict.TryGetValue(rev, out var revAmt))
            {
                if (revAmt > amt)
                {
                    dict[rev] = revAmt - amt;
                }
                else if (revAmt < amt)
                {
                    dict.Remove(rev);
                    dict[key] = amt - revAmt;
                }
                else
                {
                    dict.Remove(rev);
                }
            }
            else
            {
                if (dict.ContainsKey(key)) dict[key] += amt;
                else dict[key] = amt;
            }
        }

        return dict
            .Where(kv => kv.Value > 0)
            .Select(kv => new GraphEdgeDto { FromUserId = kv.Key.Item1, ToUserId = kv.Key.Item2, Amount = kv.Value })
            .ToList();
    }

    // Compute net balance per user
    private static Dictionary<int, decimal> BalancesFromEdges(IEnumerable<GraphEdgeDto> edges)
    {
        var bal = new Dictionary<int, decimal>();
        foreach (var e in edges)
        {
            if (!bal.ContainsKey(e.FromUserId)) bal[e.FromUserId] = 0;
            if (!bal.ContainsKey(e.ToUserId)) bal[e.ToUserId] = 0;
            bal[e.FromUserId] -= e.Amount;
            bal[e.ToUserId]   += e.Amount;
        }
        return bal;
    }

    // Greedy netting preview: reduce to a minimal set of payments (not database-mutating)
    private static (List<CycleOperationDto> steps, List<GraphEdgeDto> after) NetToMinimalTransfers(List<GraphEdgeDto> before)
    {
        var steps = new List<CycleOperationDto>();
        var bal = BalancesFromEdges(before);

        var debtors = new List<(int u, decimal amt)>();
        var creditors = new List<(int u, decimal amt)>();
        foreach (var (u, v) in bal)
        {
            if (v < 0) debtors.Add((u, -v));    // owes
            else if (v > 0) creditors.Add((u, v)); // is owed
        }

        // Sort just for determinism in the preview
        debtors = debtors.OrderByDescending(x => x.amt).ToList();
        creditors = creditors.OrderByDescending(x => x.amt).ToList();

        var i = 0; var j = 0;
        var result = new List<GraphEdgeDto>();
        while (i < debtors.Count && j < creditors.Count)
        {
            var d = debtors[i];
            var c = creditors[j];
            var pay = Math.Min(d.amt, c.amt);

            steps.Add(new CycleOperationDto
            {
                Type = "consolidate",
                FromUserId = d.u,
                ToUserId = c.u,
                Amount = pay,
                Explain = $"User {d.u} pays User {c.u} {pay} (consolidated)."
            });

            result.Add(new GraphEdgeDto { FromUserId = d.u, ToUserId = c.u, Amount = pay });

            d.amt -= pay;
            c.amt -= pay;

            if (d.amt == 0) i++;
            else debtors[i] = (d.u, d.amt);

            if (c.amt == 0) j++;
            else creditors[j] = (c.u, c.amt);
        }

        return (steps, result);
    }

    // Public: build admin preview – optionally restrict to showcase tags if you add a Tag column
    public async Task<List<CyclePreviewDto>> PreviewOffsetAsync(string? tag = null, int max = 3)
    {
        // Pick a few “showcase” groups. Here: use all unsettled debts & then split by connected component as “cases”
        var all = await _db.Debts.Where(d => !d.IsSettled).ToListAsync();

        // Split into connected components by userId so each component is one case
        var edges = BuildEdges(all);
        var adj = new Dictionary<int, List<int>>();
        void Add(int a, int b)
        {
            if (!adj.ContainsKey(a)) adj[a] = new List<int>();
            if (!adj.ContainsKey(b)) adj[b] = new List<int>();
            adj[a].Add(b); adj[b].Add(a);
        }
        foreach (var e in edges) Add(e.FromUserId, e.ToUserId);

        var visited = new HashSet<int>();
        var cases = new List<List<GraphEdgeDto>>();

        foreach (var u in adj.Keys)
        {
            if (visited.Contains(u)) continue;
            var q = new Queue<int>();
            var compUsers = new HashSet<int>();
            q.Enqueue(u); visited.Add(u); compUsers.Add(u);
            while (q.Count > 0)
            {
                var x = q.Dequeue();
                foreach (var v in adj[x])
                    if (!visited.Contains(v)) { visited.Add(v); compUsers.Add(v); q.Enqueue(v); }
            }
            var compEdges = edges.Where(e => compUsers.Contains(e.FromUserId) || compUsers.Contains(e.ToUserId)).ToList();
            if (compEdges.Count > 0) cases.Add(compEdges);
            if (cases.Count >= max) break;
        }

        var previews = new List<CyclePreviewDto>();
        int idx = 1;
        foreach (var before in cases)
        {
            var (steps, after) = NetToMinimalTransfers(before);
            previews.Add(new CyclePreviewDto
            {
                Name = $"Showcase #{idx++}",
                Before = before,
                Steps = steps,
                After = after
            });
        }
        return previews;
    }
}