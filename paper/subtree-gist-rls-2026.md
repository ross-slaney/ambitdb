# Subtree-Aware GiST Indexing for Scoped Access Control in PostgreSQL

Ross Slaney

**Abstract.** Many business applications organize data in a hierarchy—products in stores, stores in regions, regions in chains—and assign roles to users at nodes of that hierarchy so that a role's permissions apply there and at every active node beneath it. PostgreSQL Row-Level Security (RLS) enforces these rules inside the database, but sorted pagination is slow: returning 20 products sorted by price from a 1,000,000-row table scans the price index and discards unauthorized rows until 20 pass, taking 3.85 seconds for one store and over 20 seconds when a caller's products sit at the high-price end. Copying every row under each ancestor in separate sorted tables avoids scanning, but multiplies storage and write work by tree depth and slows linearly when a caller holds thousands of grants. We present a single-copy PostgreSQL Generalized Search Tree (GiST) index that orders rows strictly by sort key while summarizing each internal page's subtrees with an Euler interval bound and an ancestor-only Bloom filter. During best-first search, PostgreSQL skips unauthorized subtrees in constant time while mandatory RLS verifies every row inside one transaction. On 1,000,000 products, sorted pages finish in 0.38–0.91 ms (up to 52,600x faster than plain RLS), use 5.7x less index space than ancestor projections, and handle 10,000 individual grants in 1.72 ms.

---

## 1. Introduction

Access control in a business application decides, for every request, which rows a caller may see or modify. In many applications, the data forms a hierarchy. A retailer organizes products into stores, stores into regions, regions into chains, and chains into divisions. Authority attaches to nodes of that tree: a regional manager may view and reprice every product in a region's stores, a store manager holds the same authority over a single store, and an auditor may view products across a set of stores without modifying them.

Scoped role-based access control expresses this authority with three elements. A *permission* names an operation on data, such as *view products* or *change prices*. A *role* is a named set of permissions: a *Manager* role might carry both permissions, whereas a *Viewer* role carries only *view products*. A *grant* assigns a role to a principal—a user, group, service account, or autonomous agent—at one node of the resource tree, called its *scope*, and the role's permissions apply at that node and at every active node beneath it. Classic role-based access control (RBAC) [@sandhu96], [@ferraiolo01] defined hierarchies of *roles* over flat objects; scoped access control instead organizes the *resources* into a hierarchy, the same pattern used in Azure RBAC [@azure-overview], [@azure-scope] and in relationship-based authorization services such as Google Zanzibar [@zanzibar], OpenFGA [@openfga-parent], and SpiceDB [@authzed-list].

In PostgreSQL, the standard way to enforce access control inside the database is **Row-Level Security (RLS)** [@pg-rls]. An administrator attaches a security policy to a table so that PostgreSQL automatically evaluates an access check on every statement—whether the statement comes from an application server, a reporting tool, a direct SQL session, or an autonomous AI agent. Checking a single row fetched by primary key is fast.

[Chart rlshero, Figure 1: First-page latency for 20 products sorted by price under standard PostgreSQL Row-Level Security (RLS) versus our subtree-aware GiST index. (a) Five callers on 1,000,000 products (log scale). (b) Scaling from 10,000 to 1,000,000 products at tree depth 6 (log-log scale). Plain RLS grows linearly with table size to over 20 seconds; our index stays under 1 ms.]

Listing authorized rows in sorted pages, however, is slow under RLS. Suppose a store manager opens a product catalog showing 20 products per page, sorted by price. The store owns 100 products, while the table holds 1,000,000 products across 10,000 stores. Because the B-tree index on price interleaves all 10,000 stores together, PostgreSQL walks the price index from lowest price upward and checks the RLS policy on each row until 20 pass. Every product belonging to another store that happens to be cheaper than the store's 20th cheapest product is read and discarded.

Fig. 1 shows the resulting gap on PostgreSQL 17. An administrator who may view every row gets a page of 20 products in under a millisecond (0.93 ms). A store manager whose 100 products are spread evenly through the price range must inspect and discard 185,233 unauthorized rows, taking **3.85 seconds**. If a store's or chain's products happen to carry the highest prices in the catalog, plain RLS inspects and discards roughly **980,000 rows** and takes **more than 20 seconds** for the first page. As Fig. 1(b) illustrates, plain RLS latency grows linearly with table size $N$, turning interactive pagination into multi-second stalls as tables grow.

A natural first question is why an engineer cannot solve this with a standard composite B-tree index on `(store_id, price)`, or by collecting the caller's rows first and sorting them afterwards. A composite index on `(store_id, price)` helps only when authority attaches to a single store; it cannot serve a regional manager spanning 20 stores, a chain manager spanning 200 stores, or a tree of arbitrary depth without issuing and merging separate range scans for every store beneath the granted node. Collecting all authorized rows first and sorting them afterwards avoids reading unauthorized rows, yet for a chain manager with 20,000 products or a division manager with 200,000 products it reads and sorts every authorized row just to show the cheapest 20. Copying every row once under each of its ancestors in sorted shadow tables—the *ancestor-partitioned projections* of [@projections]—makes single-scope pages fast (~20 ms at 1,000,000 rows), but multiplies storage and write work by tree depth $D$ (706 MB for one price projection at depth 6) and degrades linearly when a caller holds thousands of separate grants (390.2 ms for 10,000 single-product grants).

This paper presents a single-copy PostgreSQL index that resolves these trade-offs inside the database engine. Rather than duplicating rows across shadow tables, we build a custom **Generalized Search Tree (GiST)** index [@hellerstein95] that partitions rows strictly by sort key—just like a B-tree—so each internal page covers a contiguous slice of prices. Alongside the price bounds, each internal page stores two compact summaries of which resource subtrees appear beneath it: a numeric tree-coordinate range (an *Euler interval bound*) and a 4,096-bit **ancestor-only Bloom filter**. During a sorted query, PostgreSQL traverses the tree in best-first price order and tests both summaries before descending. When neither matches the caller's granted subtrees, PostgreSQL skips the entire subtree in constant time without reading its child pages or table rows. Mandatory `FORCE ROW LEVEL SECURITY` verifies every returned row inside the same transaction snapshot.

Making this design work across all workloads rests on two algorithmic observations and a clean PostgreSQL enforcement boundary. First, an internal page's minimum and maximum tree coordinates prune grants near the edges of the hierarchy, but fail completely for a store sitting in the middle of the tree because every cheap page mixes low-coordinate and high-coordinate stores; adding an internal Bloom filter solves this case. Second, inserting every product's own unique identifier into internal Bloom filters saturates upper tree levels past 85% bit density at 1,000,000 rows, disabling pruning; omitting each leaf's own identifier—hashing *ancestors only*—keeps upper filters near 68% density while mapping direct leaf grants to parent probes preserves zero false negatives.

This paper makes four contributions:

- **An analysis of sorted pagination under hierarchical RLS**, explaining why scanning in sort order, composite B-trees on one container column, unordered subtree collection, ancestor projections, and interval bounding boxes alone each hit scaling walls (Sections 2 and 3).
- **Subtree-aware GiST indexing with ancestor-only Bloom filters**, combining sparse 64-bit Euler interval algebra with a single-copy, sort-partitioned GiST index and exact parent-probe derivation for direct leaf grants (Section 4).
- **Proofs of zero false negatives, soundness, and multi-axis complexity bounds** across table size $N$, depth $D$, selectivity $\sigma$, grant count $k$, and page size $P$ (Section 5), together with an in-engine PostgreSQL implementation enforcing unforgeable process-memory identity, bottom-up sorted construction, and concurrent writes (Section 6).
- **An empirical evaluation across five datasets** up to 1,000,000 rows and depth 12 comparing our index against plain PostgreSQL RLS and ancestor projections, including controlled pruning ablation, multi-axis scaling, storage, concurrency, and subtree moves (Section 7).

Section 8 discusses related work, Section 9 notes limitations and future work, and Section 10 concludes.

---

## 2. Scoped Access Control and the Pagination Problem

To keep every concept concrete before introducing data structures, we use a small retail example throughout the paper.

### 2.1 The Running Example

Fig. 2(a) shows a six-level retail hierarchy. The `root` contains division `D1`, which contains chain `C1`, which contains regions `R1` and `R2`. Region `R1` contains stores `S1` and `S2`; region `R2` contains store `S3`. Six products sit beneath those stores: `p1` (price 3) and `p2` (price 9) in `S1`; `p3` (price 5) and `p4` (price 7) in `S2`; and `p5` (price 1) and `p6` (price 2) in `S3`. Each row in the `products` table records its identifier, its price, and the resource node to which it belongs.

Three principals illustrate the model (Table 1):

- **Maria** holds the *Manager* role (carrying *view products* and *change prices*) at region `R1`. When all stores are active, Maria may view and reprice `p1` through `p4`, and nothing in `S3`.
- **Lee** holds *Viewer* at `R1` and *Manager* at `S2`. For *view products*, Lee's grant at `R1` already covers both `S1` and `S2`; for *change prices*, only `S2` qualifies.
- **Sam** is an auditor holding *Viewer* at two stores in separate regions, `S2` and `S3`, with no permission to change prices.

**Table 1. Principals, grants, and authorized products in the running example when store S2 is active versus inactive.**

| Principal | Grants | View (all active) | View (S2 inactive) |
| --- | --- | --- | --- |
| Maria | Manager at R1 | p1, p2, p3, p4 | p1, p2 |
| Lee | Viewer R1; Manager S2 | p1, p2, p3, p4 | p1, p2 |
| Sam | Viewer S2; Viewer S3 | p3, p4, p5, p6 | p5, p6 |

Four additional rules complete the access model:

1. **Groups.** Users may belong to groups, and a grant assigned to a group applies to all of its active members. Groups do not contain other groups.
2. **Validity windows.** A grant may carry optional start and end timestamps; only grants active at the query's timestamp apply.
3. **Resource deactivation.** A resource may be marked inactive—for example, when store `S2` closes. An inactive node halts downward inheritance, so Maria's grant at `R1` no longer reaches `p3` and `p4` in `S2`.
4. **Connection scope ceilings.** A database role (such as one issued to a background service or an autonomous AI agent) may be pinned to a maximum scope node, capping every query on that connection to the intersection of the caller's grants and that ceiling.

### 2.2 Formal Access Decision and Authorized Pages

Resources form a rooted tree of maximum depth $D$. For any resource $r$, let $\mathrm{anc}(r) = (r, \mathrm{parent}(r), \ldots, \mathrm{root})$ be its ancestor chain, and let $\mathrm{anc}^{+}(r)$ be the longest prefix of $\mathrm{anc}(r)$ whose nodes are all active (empty if $r$ itself is inactive). For a principal $p$, $\mathrm{resolve}(p)$ contains $p$ and all active groups of which $p$ is a member. A grant $(p', \mathit{role}, x, t_1, t_2)$ is active at time $t$ if $t \in [t_1, t_2]$.

**Definition 1 (Scoped Access Decision).** *For principal $p$, connection scope ceiling $x_{\mathrm{scope}}$ (defaulting to $\mathrm{root}$), permission $\mathit{perm}$, resource $r$, and time $t$, $\mathrm{allowed}(p, x_{\mathrm{scope}}, \mathit{perm}, r, t)$ holds if and only if: (i) $x_{\mathrm{scope}} \in \mathrm{anc}^{+}(r)$; (ii) there exist $p' \in \mathrm{resolve}(p)$, $x \in \mathrm{anc}^{+}(r)$, and an active grant $(p', \mathit{role}, x, t_1, t_2)$ with $\mathit{perm} \in \mathrm{perms}(\mathit{role})$; and (iii) if $\mathit{perm}$ is restricted to one resource type, $r$ has that type.*

Let $T$ be a protected application table of $N$ rows in which each row $r \in T$ belongs to resource $\mathrm{res}(r)$ and carries a sort value $s(r)$ and a unique primary key $\kappa(r)$ to break ties. The pair $K(r) = (s(r), \kappa(r))$ defines a strict total order on $T$.

**Definition 2 (Authorized Sorted Page).** *Given table $T$, optional application filter $\varphi$, direction $d \in \{\mathrm{ASC}, \mathrm{DESC}\}$, keyset cursor $u$ (empty for page 1, or the last key of the previous page), page size $P$, and caller $(p, x_{\mathrm{scope}}, \mathit{perm}, t)$, the authorized page is the sequence of the first $P$ rows $r \in T$ in direction $d$ over $K$ such that $K(r)$ strictly follows $u$, $\varphi(r)$ holds, and $\mathrm{allowed}(p, x_{\mathrm{scope}}, \mathit{perm}, \mathrm{res}(r), t)$ holds.*

In the running example (all stores active), Lee's first page of $P = 2$ products sorted by price is `p1` (price 3) and `p3` (price 5). Products `p5` (price 1) and `p6` (price 2) are cheaper, but they lie in `S3`, where Lee holds no grant.

Throughout the paper, $N$ is the number of rows in $T$, $D$ is hierarchy depth, $V$ is the caller's number of authorized rows, $\sigma = V / N$ is the caller's selectivity, $G$ is the caller's number of qualifying grants, $k$ is the number of minimal granted scopes (after dropping grants covered by a higher grant), and $P$ is the page size.

### 2.3 Four Existing Approaches and Why Each Hits a Wall

An authorized sorted page combines two independent dimensions: *tree membership* (which rows the caller may see) and *sort order* (which rows come first). Because standard B-tree indexes order rows along one dimension at a time, existing methods each hit a distinct scaling wall:

1. **Checking rows in sort order (Plain RLS).** PostgreSQL walks the price B-tree and evaluates the access policy on each row until $P$ rows pass. If the caller's authorized fraction $\sigma$ is spread evenly across prices, PostgreSQL examines about $P / \sigma$ rows—nearly 200,000 rows for a single store owning 0.01% of a 1,000,000-row table. If the caller's $V$ rows sit at the expensive end of the catalog, PostgreSQL examines $N - V + P$ rows before filling the first page (Fig. 3(a)). Faster per-row access checks reduce constant factors, but cannot change the number of rows scanned.
2. **Indexing one container column (`(store_id, price)`).** Adding a composite B-tree on `(store_id, price)` makes a single store fast, provided the query explicitly filters on `store_id`. It breaks as soon as authority attaches higher in the hierarchy: a regional manager covers 20 stores, a chain manager covers 200 stores, and a division manager covers 2,000 stores. In a general tree of depth $D$, no single container column matches every level at which grants may be assigned.
3. **Collecting authorized rows first, then sorting.** Finding all rows beneath the caller's granted subtrees (via a closure table or hierarchy index) eliminates scanning unauthorized rows, but the collected rows are ordered by resource rather than price. Returning the cheapest $P$ rows requires reading and sorting all $V$ authorized rows ($\Theta(V)$ work), which grows linearly with $N$ for regional, chain, and division managers.
4. **Ancestor-partitioned index projections [@projections].** Copying every row once under each of its active ancestors in sort order lets any single-scope caller read $P$ consecutive entries from one range. However, storing $D + 1$ copies per row for every indexed sort column multiplies index storage and write amplification by $O(D)$ (706 MB per sort ordering on 1,000,000 products at depth 6), requires rewriting every descendant entry when a resource is deactivated or moved, and requires $k$ separate range reads and a $k$-way merge ($O(k \cdot P \log k)$) for callers holding $k$ separate grants.

To avoid all four walls at once, we want a **single-copy index** that walks in sort order while skipping large slices of the sort order that contain no rows from the caller's authorized subtrees. Section 3 encodes the hierarchy as numeric intervals, and Section 4 places compact subtree summaries inside a sort-ordered GiST index.

---

## 3. Representing a Hierarchy with Intervals

Walking parent pointers up a tree to check whether product `p1` lies beneath region `R1` requires up to $D$ lookups per row. An older technique from graph algorithms removes tree walking altogether.

### 3.1 Euler Tour Intervals

An **Euler tour** (also called depth-first entry/exit numbering or nested intervals [@dietz82], [@tropashko]) assigns every node $x$ in a tree two integers: an entry timestamp $\mathrm{tin}(x)$ and an exit timestamp $\mathrm{tout}(x)$.

Trace around the outside of the tree in Fig. 2(a) with a running counter. When you first enter node $x$, record $\mathrm{tin}(x)$. After visiting every child and descendant of $x$ and leaving $x$, record $\mathrm{tout}(x)$. Because every descendant is entered after $x$ and exited before $x$, containment in any subtree reduces to one numeric range test:

$$r \text{ lies in the subtree of } x \iff \mathrm{tin}(x) \le \mathrm{tin}(r) \le \mathrm{tout}(x).$$

If coordinates were assigned densely ($1, 2, 3, \ldots$), inserting a single new product into store `S1` would require shifting every node to the right of `S1`. Instead, we spread intervals across a sparse 62-bit integer space $[1, 2^{62}]$ (over $4.6 \times 10^{18}$ positions). Each subtree receives spare room in its tail so ordinary inserts allocate a child interval in $O(1)$ time without touching existing siblings.

![Figure 2. The running example encoded with Euler tour intervals. (a) Each resource carries an entry/exit interval [tin, tout]; store S2 [200, 350] is inactive. (b) Maria's effective access set A is computed by subtracting inactive intervals from her active grant union, leaving sorted disjoint intervals checked by binary search.](figures/euler-intervals.svg)

### 3.2 Grants, Scope Ceilings, and Deactivations as Interval Algebra

Once every resource carries an interval $[\mathrm{tin}(x), \mathrm{tout}(x)]$, the entire access decision of Definition 1 reduces to set operations on closed integer intervals:

1. **Union of active grants:** Take the union of $[\mathrm{tin}(x), \mathrm{tout}(x)]$ across all active grants held by $\mathrm{resolve}(p)$ whose role carries $\mathit{perm}$, coalescing overlapping or nested intervals (so Lee's grant on `S2` merges automatically into Lee's grant on `R1`).
2. **Intersection with connection scope:** Intersect that union with the database role's scope ceiling interval $I_{\mathrm{scope}}$ (or $[1, 2^{62}]$ if unscoped).
3. **Subtraction of inactive subtrees:** Remove $[\mathrm{tin}(d), \mathrm{tout}(d)]$ for every currently deactivated resource $d \in \mathcal{D}$.

The caller's exact effective authorization set is therefore:

$$\begin{aligned}
\mathcal{A}(p, \mathit{perm}, t) = {} & \Bigl(\bigcup_{x \in G^+} [\mathrm{tin}(x), \mathrm{tout}(x)] \cap I_{\mathrm{scope}}\Bigr) \\
& \setminus \bigcup_{d \in \mathcal{D}} [\mathrm{tin}(d), \mathrm{tout}(d)].
\end{aligned}$$

Fig. 2(b) illustrates this calculation for Maria (`Manager` at `R1 [30, 400]`) after store `S2 [200, 350]` closes. Subtracting `[200, 350]` leaves two sorted, disjoint intervals: `[30, 199]` and `[351, 400]`.

Two immediate benefits follow. First, testing whether any product $r$ is authorized requires zero joins and zero parent-pointer walks—only one binary search of $\mathrm{tin}(r)$ in the sorted array $\mathcal{A}$, in $O(\log |\mathcal{A}|)$ CPU steps. Second, granting a role, revoking a role, or deactivating an entire store takes $O(1)$ time and modifies **zero product rows**, unlike ancestor projections, which must delete and later re-insert every descendant row when a store closes [@projections].

### 3.3 Why Interval Bounds Alone Fail on Middle-of-Tree Stores

Euler intervals make testing one row fast, yet they do not by themselves let a sorted index skip unauthorized pages. Consider a search tree ordered by price where each internal page records both its price range `[min_price, max_price]` and its Euler coordinate bounding box `[min_tin, max_tin]`. Before descending into a cheap page, the database checks whether `[min_tin, max_tin]` overlaps $\mathcal{A}$.

Fig. 3(b) shows why that bounding box succeeds on one far-end caller and fails completely on another:

- **Right-edge chain (pruned cleanly):** Suppose the final chain in depth-first order (`Chain 50`, whose `tin` values lie in the top 2% of the number line) carries the highest prices in the table. Every cheap page contains products only from chains 1 through 49, so its `max_tin` falls strictly below Chain 50. The interval bound `[min_tin, max_tin]` misses Chain 50, and PostgreSQL skips every cheap page in $O(1)$.
- **Middle-of-tree store (cannot be pruned):** Now suppose a single store sitting near the middle of the tree (`Store 5,000` out of `10,000`, `tin` near 50%) carries premium prices while the other 9,999 stores have uniform prices. Because every cheap page mixes roughly 85 products drawn across stores `1..4,999` and `5,001..10,000`, its `min_tin` sits near Store 1 and its `max_tin` sits near Store 10,000. Its bounding box `[min_tin, max_tin]` therefore spans almost the entire tree and **overlaps Store 5,000 on every single cheap page**.

As Section 7.3 confirms empirically, an Euler-bounding-box-only index reads 12,117 index buffers (62.7 ms) for that mid-tree store—saving only 25 buffers compared to having no authorization pruning at all (12,142 buffers, 63.9 ms). Skipping those cheap pages requires answering a *set-membership* question on each internal page: **"Does any row in this price bucket descend from Store 5,000?"** Section 4 answers that question inside a PostgreSQL GiST index.

![Figure 3. Two bottlenecks in hierarchical sorted pagination on 1,000,000 products. (a) Plain RLS walks the price B-tree and discards 983,659 rows (20.5 s) before reaching a high-priced store. (b) In a price-ordered tree, cheap pages mix low-tin and high-tin stores, so their [min_tin, max_tin] range swallows a middle-of-tree store on every cheap page; an ancestor Bloom filter skips them in O(1).](figures/bounding-box-trap.svg)

---

## 4. Subtree-Aware GiST Indexing with Ancestor-Only Bloom Filters

We now combine price ordering, Euler interval bounds, and ancestor-only Bloom filters inside a single PostgreSQL index that stores **one physical entry per row**.

### 4.1 GiST and Bloom Filters in Plain Terms

In a standard B-tree, internal pages store split keys separating sorted ranges of one column. PostgreSQL's **Generalized Search Tree (GiST)** [@hellerstein95] separates physical tree management from search semantics: PostgreSQL handles disk pages, buffer pooling, write-ahead logging (WAL), crash recovery, MVCC visibility, and concurrent splits, while an extension supplies six callbacks:

1. `union`: build one summary key representing all child entries on a page.
2. `penalty`: measure how much inserting a new entry expands each child summary so PostgreSQL routes inserts to the tightest branch.
3. `picksplit`: partition an overflowed page cleanly into left and right pages.
4. `sortsupport`: define a total ordering for bottom-up bulk index construction.
5. `consistent`: given an internal summary (or leaf) and a query, return `false` if *no matching row can exist* inside that subtree.
6. `distance`: for ordered top-$P$ queries (`ORDER BY key <-> query LIMIT P`), return a lower bound on the sort key of every row inside a subtree so PostgreSQL's min-heap priority queue visits subtrees in exact sort order.

To summarize subtree membership compactly inside `union`, we use a **Bloom filter** [@bloom70]: a fixed-size array of $m$ bits initialized to zero. Adding a key hashes it to $h$ bit positions and sets those bits to 1. Testing a key checks the same $h$ bits. If any bit is 0, the key was *definitely never added* (zero false negatives). If all $h$ bits are 1, the key is *probably* present (a small false-positive rate that may read one extra page, never affecting correctness). Combining child filters in `union` is a single bitwise OR.

### 4.2 Key Layout and Sort-Only Partitioning

For each indexed sort ordering on table $T$, a single key column (maintained atomically by a row trigger) is indexed with GiST:

- **Leaf entry ($32 + 8 \cdot n_{\mathrm{anc}}$ bytes):** stores `(sort_val, tie_key, tin, n_anc, anc_tins[0..n_anc-1])`, where `anc_tins[0]` is the row's own `tin`, `anc_tins[1]` is its parent's `tin`, and so on up to the root (capped at depth 16, with a truncation flag if deeper). At depth 6, one leaf entry occupies **80 bytes**—storing the entire ancestor chain inline in one index tuple instead of duplicating the row six times.
- **Internal summary (568 bytes):** summarizes every leaf in its subtree with:
  1. exact sort bounds `[(min_sort, min_tie), (max_sort, max_tie)]`,
  2. exact Euler coordinate bounds `[min_tin, max_tin]`,
  3. a **4,096-bit (512-byte) Bloom filter** using $h = 3$ 12-bit probes derived from one 64-bit SplitMix64 hash, and
  4. a 1-byte `saturated` flag set whenever more than 85% of bits (3,480 of 4,096) are set or any descendant had a truncated ancestor chain.

Crucially, `penalty`, `picksplit`, and `sortsupport` organize the tree **strictly by `(sort_val, tie_key)`**, ignoring `tin` during layout. Every internal page therefore covers a clean, non-overlapping slice of prices—just like a B-tree—while its `[min_tin, max_tin]` range and Bloom filter record which hierarchy subtrees appear in that slice.

### 4.3 Best-First Search with Three-Layer Pruning

An application queries the table with standard SQL:

```sql
SELECT id, name, price
FROM products
WHERE sort_key @> auth_query('product.view')
ORDER BY sort_key <-> auth_query('product.view'),
         id ASC
LIMIT 20;
```

The `STABLE` function `auth_query` executes **once per statement**, computing the sorted disjoint intervals $\mathcal{A}$, the Bloom probe array $S_{\mathrm{probe}}$, sort direction, and optional keyset cursor $u$. Algorithm 1 shows how PostgreSQL's kNN priority queue drives `consistent` and `distance`.

<!-- algorithm: Subtree-aware GiST best-first pagination callbacks. -->
```
ALGORITHM SubtreeAwarePage(root, q, P)
  // q = (intervals A, probes S_probe, dir, cursor u)
  PQ <- min-heap holding (Distance(root, q), root)
  out <- empty list
  WHILE PQ not empty AND |out| < P:
    (d, e) <- pop-min(PQ)
    IF e is a leaf entry:
      IF LeafConsistent(e, q): append e to out
    ELSE:  // internal summary
      IF NOT InternalConsistent(e, q): CONTINUE
      FOR EACH child c IN ReadPage(e.child_ptr):
        push(PQ, (Distance(c, q), c))
  RETURN out

FUNCTION InternalConsistent(in, q):
  IF q.has_cursor AND AllKeysBeforeOrAt(in, q.u, q.dir):
    RETURN FALSE
  IF q.is_admin: RETURN TRUE
  IF |q.A| == 0: RETURN FALSE
  IF NOT IntervalOverlaps(in.min_tin, in.max_tin, q.A):
    RETURN FALSE
  IF q.use_bloom AND NOT in.saturated:
    FOR EACH s IN q.S_probe:
      IF BloomTest(in.bloom, s): RETURN TRUE
    RETURN FALSE
  RETURN TRUE

FUNCTION LeafConsistent(leaf, q):
  IF q.has_cursor AND KeyBeforeOrAt(leaf, q.u, q.dir):
    RETURN FALSE
  IF q.is_admin: RETURN TRUE
  RETURN BinarySearch(q.A, leaf.tin)

FUNCTION Distance(entry, q):
  IF entry is leaf:
    RETURN -entry.sort_val IF q.desc ELSE entry.sort_val
  RETURN -entry.max_sort IF q.desc ELSE entry.min_sort
```

Whenever PostgreSQL pops the cheapest internal summary from its min-heap, `InternalConsistent` applies three fast checks before reading any child page:

1. **Cursor exclusion:** If a keyset cursor is active and every key in the subtree lies at or behind the cursor, skip it.
2. **Euler interval overlap:** If `[min_tin, max_tin]` does not overlap any interval in $\mathcal{A}$ (checked via binary search), skip it.
3. **Ancestor Bloom check:** If Bloom probing is enabled and the filter is not saturated, probe `in.bloom` for each $s \in S_{\mathrm{probe}}$; if none hits, skip the entire subtree.

Fig. 4 traces Algorithm 1 for Lee (`view products`, scope `{R1}`, page size 2). Entry `N1` holds the lowest prices (`[1, 2]`) and is popped first. Both its Euler bound and its Bloom filter miss `R1`, so `N1` is skipped without reading `p5` or `p6`. Entry `N2` (`[3, 5]`) matches `R1`, reads its leaf page, and returns `p1` and `p3`. Having filled `LIMIT 2`, PostgreSQL stops without reading `N3`.

![Figure 4. Best-first search inside a sort-partitioned GiST index for Lee (first 2 products in region R1, sorted by price). Child N1 is popped first because it holds the lowest prices, then skipped immediately because neither its Euler bound nor its ancestor Bloom filter matches R1. Child N2 returns p1 and p3, and N3 is never read.](figures/gist-search-trace.svg)

### 4.4 Why Internal Bloom Filters Store Ancestors Only

A subtle saturation problem arises if `union` hashes every `anc_tins` entry—including each product's *own* unique `tin`—into internal Bloom filters. A brief calculation makes the cause clear.

With bottom-up packing (~90% page fill), an 8 KB leaf page holds roughly 85 products (at 80 bytes per leaf plus tuple overhead), and an 8 KB internal page holds 13–14 internal summaries (at 568 bytes each). Consequently, a **Level-1** internal summary covers ~85 products, and a **Level-2** internal summary (one level higher) covers $13 \times 85 \approx 1{,}100$ products.

Count the distinct identifiers hashed into a Level-2 summary's 4,096-bit Bloom filter on a 1,000,000-product uniform-price catalog (10,000 stores, 500 regions, 50 chains, 5 divisions, 1 root):

- **Full-ancestry Bloom (including each product's own ID):** 1,100 unique product IDs $+$ ~1,040 distinct store IDs $+$ ~450 regions $+$ ~50 chains $+$ 6 higher nodes $\approx 2{,}650$ distinct keys. For a Bloom filter of $m = 4{,}096$ bits and $h = 3$ hashes [@bloom70], the expected fraction of bits set to 1 is:
  $$f(n) = 1 - \left(1 - \frac{1}{m}\right)^{h n} \approx 1 - e^{-h n / m}.$$
  At $n = 2{,}650$, $f(2650) \approx 1 - e^{-3 \cdot 2650 / 4096} = 85.6\%$. Because this exceeds the 85% saturation threshold, almost every Level-2 summary marks `saturated = 1` and disables Bloom pruning, forcing PostgreSQL to descend into every Level-2 node and inspect all 13 Level-1 children individually.
- **Ancestor-only Bloom (omitting each leaf's own ID):** Whenever a leaf has a parent (`n_anc > 1`), `union` hashes only strict ancestors (`anc_tins[1..n_anc-1]`), omitting `anc_tins[0]`. All 1,100 unique product IDs disappear from internal filters. Level-2 key load drops to $n \approx 1{,}550$, reducing expected bit density to:
  $$f(1550) \approx 1 - e^{-3 \cdot 1550 / 4096} = 67.9\% < 85\%.$$
  Level-2 internal summaries stay unsaturated, pruning 1,100-product price slices one level higher in the tree and cutting mid-tree far-end buffer touches roughly in half (Section 7.5).

**Handling direct grants on individual leaves with zero false negatives.** Because a product's own `tin` is omitted from internal Bloom filters, probing for that product's `tin` directly would miss. We prevent false negatives when deriving $S_{\mathrm{probe}}$:

- If a grant sits on a container above the target resource type (store, region, chain, division, root), that container appears at index $\ge 1$ in every descendant's `anc_tins`, so we add `tin(grant)` to $S_{\mathrm{probe}}$.
- If a grant sits directly on a *strict leaf resource type* (a type that cannot have children, such as `product`), the only matching row is the product itself, whose parent sits at `anc_tins[1]`. We add `parent_tin(grant)` to $S_{\mathrm{probe}}$ instead and deduplicate—collapsing many direct product grants inside one store into a single store probe.
- If a permission is untyped or applies to a self-referential type (where a node may match both itself and descendants), we add **both** `tin(grant)` and `parent_tin(grant)`.
- Finally, if the deduplicated probe count exceeds 256 (for instance, 10,000 direct grants scattered across thousands of stores), we disable Bloom probing (`use_bloom = false`). When grants span hundreds or thousands of distinct containers, selectivity is already high (~1%–5%), so streaming best-first search finds 20 matching rows within the first few leaf pages without paying a per-probe loop.

---

## 5. Correctness and Complexity

### 5.1 Zero False Negatives

**Theorem 1 (Zero False Negatives).** *Let $r \in T$ be a row whose leaf key lies in the GiST subtree rooted at internal summary $u$. If $r$ satisfies Definition 1 for query $q$ and strictly follows cursor $u_q$, then `InternalConsistent(u, q)` returns `true`.*

*Proof.* We check each pruning layer in Algorithm 1. First, $u$ records the exact minimum and maximum `(sort_val, tie_key)` of its subtree; since $K(r)$ strictly follows $u_q$, at least one extreme of $u$ follows $u_q$, so Layer 1 passes. Second, if `q.is_admin`, `InternalConsistent` immediately returns `true`; otherwise, since $r$ satisfies Definition 1, $\mathrm{tin}(\mathrm{res}(r)) \in \mathcal{A}$. Because $u.\mathrm{min\_tin} \le \mathrm{tin}(\mathrm{res}(r)) \le u.\mathrm{max\_tin}$, the range $[u.\mathrm{min\_tin}, u.\mathrm{max\_tin}]$ intersects $\mathcal{A}$, so Layer 2 passes.

Third, suppose Layer 3 runs (`q.use_bloom = true` and `u.saturated = 0`). Because `u.saturated = 0`, no descendant leaf had a truncated ancestor chain, so `leaf.anc_tins` holds the full path $\mathrm{anc}(\mathrm{res}(r))$. By Definition 1, some active grant at $x \in \mathrm{anc}^{+}(\mathrm{res}(r))$ authorizes $r$, so $\mathrm{tin}(x) = \mathrm{leaf.anc\_tins}[j]$ for some $j \ge 0$.

- *Case 1 ($j \ge 1$):* $x$ is a strict ancestor of $\mathrm{res}(r)$, so `union` hashed $\mathrm{tin}(x)$ into `u.bloom` (propagated upward by bitwise OR). Either $\mathrm{tin}(x) \in S_{\mathrm{probe}}$, or a higher qualifying ancestor $x'$ on the same path is in $S_{\mathrm{probe}}$, whose `tin` lies at index $j' > j \ge 1$ and is also in `u.bloom`.
- *Case 2 ($j = 0$, $n_{\mathrm{anc}} = 1$):* $\mathrm{res}(r)$ is the root itself; `union` hashes `anc_tins[0]` whenever $n_{\mathrm{anc}} = 1$, and $\mathrm{tin}(x) \in S_{\mathrm{probe}}$.
- *Case 3 ($j = 0$, $n_{\mathrm{anc}} > 1$):* $x = \mathrm{res}(r)$ has parent $y = \mathrm{parent}(x)$, so $\mathrm{tin}(y) = \mathrm{leaf.anc\_tins}[1]$ was hashed into `u.bloom`. By Section 4.4, $\mathrm{tin}(y) \in S_{\mathrm{probe}}$ (unless a higher qualifying ancestor covers $x$, reducing to Case 1).

In every case, at least one probe $s \in S_{\mathrm{probe}}$ was added to `u.bloom`. Because a Bloom filter has zero false negatives [@bloom70], `BloomTest` returns `true`, so `InternalConsistent(u, q)` returns `true`. $\square$

### 5.2 Exactness and Soundness

**Theorem 2 (Exactness and Soundness).** *When every row's sort key reflects the current resource tree, Algorithm 1 returns the exact authorized page of Definition 2; furthermore, every returned row satisfies Definition 1 regardless of index state.*

*Proof.* Every protected table enables PostgreSQL `FORCE ROW LEVEL SECURITY` evaluating `LeafConsistent` against the exact interval set $\mathcal{A}$ computed from the same transaction snapshot. No unauthorized row can be returned, even if an internal Bloom filter produces false positives (*soundness*). For *exactness*, `Distance(u, q)` returns $\min_{r \in u} s(r)$ (ascending) or $-\max_{r \in u} s(r)$ (descending), which is a valid lower bound on every leaf in $u$'s subtree. Best-first search on a min-heap therefore visits matching leaves in non-decreasing distance order; Theorem 1 ensures no authorized leaf is pruned; PostgreSQL breaks sort ties using `ORDER BY id`; and stopping at `LIMIT P` yields the exact Definition 2 page. $\square$

### 5.3 Multi-Axis Complexity Comparison

**Theorem 3 (Cost Bounds).** *Let $B_L$ be the GiST leaf page capacity ($\approx 85$ entries per 8 KB page at $D=6$), $I$ the number of indexed sort orderings, and $p_{\mathrm{fp}}(u) \le 1 - (1 - (1 - e^{-h n_{\mathrm{anc}}(u)/m})^h)^{|S_{\mathrm{probe}}|}$ the Bloom false-positive probability at internal summary $u$. Then:*

1. **Storage:** Each sort index holds $N$ leaf entries of size $32 + 8D$ bytes, using $O(N \cdot (1 + D / B_L))$ pages—one entry per row, versus $O(N \cdot D)$ physical rows per sort ordering under ancestor projections [@projections].
2. **Reads:** Building `auth_query` runs once in $O((G + |\mathcal{D}|) \log(G + |\mathcal{D}|))$ time. When upper Bloom filters stay unsaturated, pruning skips unauthorized price slices in $O(1)$ per bucket, giving $O(P \log N + P_{\mathrm{fp}})$ page visits, where $P_{\mathrm{fp}}$ is the small expected count of false-positive buckets visited before the $P$-th match. Because ancestor chains are checked inline rather than joined across $D$ levels, read latency is **$O(1)$ in tree depth $D$** (up to modest leaf-width growth). When grant count $k > 256$, disabling Bloom hands off to dense kNN streaming in $O(\min(P / \sigma, N) / B_L)$ leaf pages, avoiding the $O(k \cdot P)$ cliff of projections.
3. **Writes, Deactivations, and Moves:** Inserting one row writes one heap row and one GiST tuple per sort ordering in $O(I \log N)$ time with amortized $O(1)$ Euler gap allocation. Deactivating or reactivating a subtree updates one resource row ($O(1)$) and rewrites **zero** application rows. Moving a subtree covering $N_x$ rows updates those $N_x$ rows' sort keys in $O(N_x \cdot I \log N)$ time—independent of $D$ in row count.

Table 2 compares all three approaches across every workload axis.

**Table 2. Asymptotic Big-O comparison across workload axes ($N$: rows, $D$: depth, $\sigma$: selectivity, $k$: minimal grants, $P$: page size, $I$: indexed sort orderings, $N_x$: rows in a moved or inactive subtree).**

| Workload axis | Plain PostgreSQL RLS [@shrbac] | Ancestor projections [@projections] | Subtree-aware GiST (ours) |
| --- | --- | --- | --- |
| Read (uniform selectivity $\sigma$) | $O((P/\sigma) \cdot D)$ | $O(k \cdot P \log k + P \cdot D)$ | $O(P \log N + P_{\mathrm{fp}})$, **$O(1)$ in $D$** |
| Read (far-end tail or mid-tree) | $O(N \cdot D)$ | $O(k \cdot P \log k + P \cdot D)$ | $O(P \log N + P_{\mathrm{fp}})$ |
| Read (high fan-out $k > 256$) | $O((P/\sigma) \cdot D)$ | $O(k \cdot P \log k)$ (linear cliff) | $O((P/\sigma)/B_L)$ (dense kNN) |
| Storage per sort ordering | $O(N)$ (B-tree only) | $O(N \cdot D)$ ($D+1$ copies/row) | $O(N \cdot (1 + D/B_L))$ (1 entry/row) |
| Single row insert | $O(I \log N)$ | $O(I \cdot D \log(ND))$ | $O(I \log N)$ |
| Deactivate / reactivate subtree | $O(1)$ | $O(N_x \cdot I \cdot D \log(ND))$ | **$O(1)$** (0 rows rewritten) |
| Move subtree ($N_x$ rows) | $O(1)$ | $O(N_x \cdot I \cdot D \log(ND))$ | $O(N_x \cdot I \log N)$ |
| Enforcement boundary | Mandatory in-DB RLS | Application ORM library | Mandatory in-DB `FORCE RLS` |

---

## 6. Implementation in PostgreSQL

We implemented this design as a PostgreSQL C extension, **AmbitDB** (`pg_ambit`) [@ambitdb]. Making the index safe and fast under real PostgreSQL workloads requires four systems design mechanisms beyond the core tree callbacks (Fig. 5).

![Figure 5. Mandatory in-engine PostgreSQL enforcement boundary. Every client connects under a registered database role. Active delegate identity lives in backend process memory (cleared automatically on commit or abort), DDL and executor hooks prevent tampering, FORCE ROW LEVEL SECURITY validates every row under one transaction snapshot, and the subtree-aware GiST index accelerates sorted reads.](figures/engine-architecture.svg)

### 6.1 Unforgeable Identity and Mandatory `FORCE RLS`

PostgreSQL applications frequently pass caller identity into RLS policies through session variables (`SET LOCAL app.user_id = ...`). That convention is fragile: any SQL injection, misconfigured connection pooler, or autonomous agent with direct SQL access can forge `SET`, and pooled connections can leak a prior request's identity across transactions.

AmbitDB avoids session-variable identity altogether. Every connecting database role is registered in one of three modes: *administrator* (schema migrations), *direct* (permanently bound to one principal and optional scope ceiling—well suited to service accounts and autonomous agents), or *delegate* (a trusted backend pool permitted to call a privileged C function switching the active principal for the current transaction). The active delegate principal is stored strictly in **backend process memory**, invisible to `SHOW` and unmodifiable via `SET` or `set_config()`. PostgreSQL transaction and subtransaction callbacks unconditionally clear this memory on every `COMMIT` and `ABORT` and save/restore it across `SAVEPOINT` and `ROLLBACK TO SAVEPOINT`.

Around query execution, standard PostgreSQL utility and executor hooks prevent non-administrators from disabling RLS, altering policies, or touching internal catalog tables; record which columns an `UPDATE` modifies so triggers can enforce column-level permissions (such as requiring a separate permission to alter prices); and cap `statement_timeout` and `work_mem`. Every protected table enables `FORCE ROW LEVEL SECURITY` using the `@>` interval predicate, so reads and writes from every client share one ACID MVCC snapshot.

### 6.2 Bottom-Up Sorted Construction and Planner Selectivity

Two PostgreSQL planner and index-build mechanisms are essential for consistent performance across table sizes and page sizes:

1. **Custom `@>` selectivity estimation.** By default, PostgreSQL assigns a hardcoded `0.001` selectivity estimate to custom containment operators. On a 10,000-row table, PostgreSQL therefore estimates $10{,}000 \times 0.001 = 10$ matching rows—fewer than `LIMIT 20`—and abandons streaming GiST kNN for a `Bitmap Index Scan + Sort`, materializing and RLS-checking all 10,000 rows (139.5 ms instead of 0.38 ms). The same cliff strikes 100,000 rows when `LIMIT 200` exceeds $100{,}000 \times 0.001 = 100$ (19.5 ms instead of 4.45 ms). Supplying a custom restriction selectivity estimator—returning the exact authorized span fraction for constant queries and a conservative `0.25` for runtime `STABLE` queries—ensures streaming GiST kNN beats `Bitmap + Sort` for bounded `LIMIT` queries while still allowing selective equality B-trees (such as `WHERE store_id = ...`) to win when appropriate.
2. **Sorted bottom-up GiST build (`sortsupport`).** Without a `sortsupport` comparator, PostgreSQL builds a GiST index via top-down buffered inserts, leaving leaf pages roughly 60% full with overlapping sibling sort ranges. Ordering leaves strictly by `(sort_val, tie_key)` activates PostgreSQL's bottom-up sorted builder, packing pages near 90% fill, shrinking 1,000,000-row index size by **35.7%** (193.6 MB to 124.5 MB), and eliminating sibling sort-range overlap.

### 6.3 Concurrent Writes and Sparse Interval Allocation

Concurrent inserts into an Euler-encoded tree require two safeguards:

1. **Two-tier advisory locking.** Locking a single global tree-metadata row `FOR UPDATE` on every resource insert serializes writers even when they insert products into completely different stores (capping 8 concurrent workers at ~326 rows/s on 1,000,000 rows). Instead, ordinary inserts acquire a *shared* tree-level advisory lock plus an *exclusive* per-parent advisory lock hashed by parent identifier, allowing distinct stores to write in parallel while full-tree Euler rebuilds take the tree-level lock exclusively. Ordinary leaf inserts also avoid updating a global tree-version counter because they never alter existing ancestor intervals.
2. **Width-2 leaf interval allocation.** Giving each new child half of its parent's remaining tail (`tail / 2`) sounds generous, but halving a 41-bit store gap exhausts the tail in just 41 consecutive inserts, triggering repeated subtree respaces under bulk loads. Because strict leaf resource types (such as `product`) cannot have children, AmbitDB allocates exact **width 2** per leaf—allowing over $10^{12}$ inserts per store before respacing—while container types allocate $\min(\text{tail} / 64,\; \text{parent\_span} / 4096)$.

### 6.4 Atomic Subtree Moves

When a region moves to a new chain, its descendants receive updated Euler intervals and ancestor chains. Rather than rewriting rows one by one in a trigger loop, AmbitDB refreshes all affected sort keys in one set-based recursive query inside the moving transaction, temporarily favoring index lookups on `resource_id` for localized subtrees so PostgreSQL never scans the full table.

---

## 7. Evaluation

### 7.1 Setup, Datasets, and Exactness Verification

We evaluate our PostgreSQL extension across five questions: (RQ1) how it compares to plain PostgreSQL RLS and ancestor projections at 1,000,000 rows; (RQ2) what each pruning layer contributes in a controlled ablation; (RQ3) how latency and buffer work scale across table size $N$, tree depth $D$, grant count $k$, and page size $P$; (RQ4) what the storage, build time, write, move, and concurrency costs are; and (RQ5) how key systems design choices affect performance.

**Platform and measurement.** All PostgreSQL RLS and GiST experiments ran on one Apple M1 Max laptop (10 CPU cores, 32 GB RAM) inside Docker running PostgreSQL 17.12. Because all five datasets fit in shared memory, warm-cache **8 KB buffer hits** (`shared_hit + shared_read` from `EXPLAIN (ANALYZE, BUFFERS, FORMAT JSON)`) provide an exact, hardware-independent count of page work alongside median execution latency (milliseconds across repeated runs after warm-up). Comparisons against ancestor-partitioned projections cite published PostgreSQL 16 medians from [@projections] on the identical 1,000,000-product retail hierarchy and Apple Silicon hardware class.

**Datasets.** Our deterministic generator builds five hierarchies:

- 10,000 products, depth 6 (100 stores, 10,133 resources);
- 100,000 products, depth 3 (1,000 stores directly under root, 101,002 resources);
- 100,000 products, depth 6 (1,000 stores, 101,156 resources);
- 102,400 products, depth 12 (binary-branching 12-level hierarchy down to 1,024 stores, 104,447 resources); and
- 1,000,000 products, depth 6 (5 divisions, 50 chains, 500 regions, 10,000 stores, 1,010,556 resources—matching [@projections]), extended with two adversarial cases: a **mid-tree far-end store** (store 5,000 of 10,000 whose 100 products carry the highest prices) and a **50%-inactive region** (10 of 20 stores deactivated inside one region).

**Exactness verification.** Before timing any read query, the benchmark harness checks exact row-by-row `(id, price)` equality between our GiST query and an independent reference SQL query over the Euler intervals. Every query matched the reference output exactly.

### 7.2 Comparison with PostgreSQL RLS and Projections on 1,000,000 Rows

Table 3 compares plain PostgreSQL RLS, ancestor-partitioned projections [@projections], and our subtree-aware GiST index across all callers on 1,000,000 products (page size 20, sorted by price).

**Table 3. First page of 20 products sorted by price on 1,000,000 products (depth 6). Plain RLS and our GiST index ran on PostgreSQL 17; Projections [@projections] reports published PostgreSQL 16 medians on the same retail hierarchy.**

| Caller (share of table) | Plain RLS (ms) | RLS (bufs) | Proj. [@projections] (ms) | GiST (ms) | GiST (bufs) | Speedup (RLS / Proj.) |
| ------------------------------- | ---: | ---: | ---: | ---: | ---: | ---: |
| Administrator (100%) | 0.925 | 156 | 14.0 | **0.724** | 149 | 1.3x / 19.3x |
| Division (~20%) | 2.215 | 501 | --- | **0.472** | 110 | 4.7x / --- |
| Region manager (0.2%) | 199.591 | 49,786 | 18.6 | **0.547** | 137 | 365x / 34.0x |
| Uniform store manager (0.01%) | 3,852.014 | 927,687 | 22.6 | **0.614** | 165 | 6,274x / 36.8x |
| Mid-tree far-end store (0.01%) | 20,493.280 | 4,925,935 | --- | **0.906** | 498 | 22,620x / --- |
| High-price tail chain (2%) | 20,159.665 | 4,907,116 | 16.4 | **0.383** | 109 | 52,636x / 42.8x |
| 100 stores ($k=100$, 1%) | 40.944 | 10,874 | 21.8 | **0.589** | 128 | 69.5x / 37.0x |
| 10,000 single products (1%) | --- | --- | 390.2 | **1.723** | 134 | --- / **226x** |
| Scoped DB role (1 store) | --- | --- | --- | **0.501** | 165 | --- / --- |
| Region with 50% stores inactive | --- | --- | --- | **0.764** | 167 | --- / --- |
| Explicit SQL filter (`store_id`) | **0.754** | 152 | 12.8 | 1.604 | 492 | 0.47x / 8.0x |

Every primary caller completes in **under 1 millisecond** (0.38–0.91 ms, 109–498 buffer hits):

- **Uniform store manager (0.01%):** 0.614 ms (165 buffers)—**6,274x faster** than plain RLS (3,852 ms, 927,687 buffers) and **36.8x faster** than projections (22.6 ms).
- **High-price tail chain (2%):** 0.383 ms (109 buffers)—**52,636x faster** than plain RLS (20,160 ms) and **42.8x faster** than projections (16.4 ms).
- **Mid-tree far-end store (0.01%):** 0.906 ms (498 buffers)—**22,620x faster** than plain RLS (20,493 ms, 4.93 million buffers).
- **10,000 single-product grants:** 1.723 ms (134 buffers)—**226x faster** than projections (390.2 ms), removing the high-fan-out slowdown completely.
- **Scoped DB role and 50%-inactive region:** 0.501 ms (165 buffers) and 0.764 ms (167 buffers), showing no overhead for connection scope ceilings or interval subtraction.
- **Explicit SQL store filter (`WHERE store_id = ...`):** When a query already filters to one store, plain RLS uses the `(store_id, price, id)` B-tree directly in 0.754 ms (152 buffers), while our extension takes 1.604 ms (492 buffers) because it also checks the stored key column on fetched rows (still 8x faster than projections' 12.8 ms multi-statement round trip).

### 7.3 Controlled Pruning Ablation

To isolate what each pruning layer contributes on the exact same 1,000,000-row index, we toggled the GiST index across three modes: *sort-only* (disables both Euler bounds and Bloom filters), *Euler-only* (enables `[min_tin, max_tin]` without Bloom), and *full* (enables both). Table 4 and Fig. 6 report the results.

**Table 4. Controlled pruning ablation on 1,000,000 products (depth 6): median latency and 8 KB buffer hits across four modes.**

| Caller | Plain RLS | GiST sort-only | GiST Euler-only | GiST full (Euler+Bloom) | Bloom gain |
| --- | ---: | ---: | ---: | ---: | ---: |
| Administrator | 0.76 ms (156) | 0.53 ms (149) | 0.54 ms (149) | **0.53 ms (149)** | 1.0x |
| Region manager | 213.70 ms (49,786) | 0.90 ms (234) | 0.90 ms (234) | **0.50 ms (137)** | 1.8x (1.7x bufs) |
| Uniform store | 3,843.24 ms (927,687) | 10.33 ms (2,497) | 13.01 ms (2,497) | **0.50 ms (165)** | **25.9x** (15.1x bufs) |
| Mid-tree far-end store | 20,431.11 ms (4,925,935) | 63.93 ms (12,142) | 62.74 ms (12,117) | **0.75 ms (498)** | **83.4x** (24.3x bufs) |
| High-price tail chain | 20,490.09 ms (4,907,116) | 57.06 ms (12,095) | **0.43 ms (109)** | **0.46 ms (109)** | 1.0x (Euler: 111x) |
| 100 stores | 40.94 ms (10,874) | 0.62 ms (132) | 0.54 ms (132) | **0.59 ms (128)** | 1.0x (dense kNN) |

[Chart ablation, Figure 6: Controlled ablation of 8 KB buffer hits (log scale) on 1,000,000 products. Euler bounds alone skip the right-edge tail chain (12,095 down to 109 buffers) but miss the middle-of-tree store (12,117 buffers); adding ancestor-only Bloom filters reduces middle-of-tree store buffers by 24x (down to 498).]

The ablation confirms Section 3.3 directly:

1. **Right-edge tail chain:** Euler `[min_tin, max_tin]` alone reduces buffers **111x** (12,095 to 109) and latency **133x** (57.06 to 0.43 ms).
2. **Mid-tree far-end store:** Euler bounds alone save just 25 of 12,142 buffers (62.74 ms vs. 63.93 ms) because cheap pages span both sides of the middle store. Adding ancestor-only Bloom filters cuts buffers **24.3x** (12,117 to 498) and latency **83.4x** (62.74 to 0.75 ms).
3. **Uniform store:** Ancestor-only Bloom filters reduce buffers **15.1x** (2,497 to 165) and latency **25.9x** (13.01 to 0.50 ms).

Even *sort-only* GiST is 320–400x faster than plain RLS on far-end callers because checking `tin` directly inside index leaves avoids nearly a million random table heap lookups.

### 7.4 Scaling Across Table Size, Depth, Grant Fan-Out, and Page Size

Table 5 and Fig. 7 test each Big-O axis from Theorem 3 independently:

- **Table size $N$ (10k to 1M, $D=6$):** As shown on Page 1 (Fig. 1(b)), plain RLS slows down linearly by 126x–142x over 100x table growth, while our GiST index remains under 1 ms (0.44 to 0.61 ms for a uniform store; 0.37 to 0.91 ms for a mid-tree far-end store).
- **Hierarchy depth $D$ ($D=3, 6, 12$ at $N \approx 100\text{k}$):** Quadrupling tree depth leaves latency flat—0.54, 0.53, and 0.48 ms on a uniform store, and 0.43, 0.44, and 0.45 ms on a mid-tree far-end store—confirming **$O(1)$ read scaling in depth $D$**.
- **Grant fan-out $k$ ($k=1$ to $10{,}000$ at $N=1\text{M}$):** Fig. 7 contrasts ancestor projections [@projections] with our GiST index. Projections climb linearly from 15.5 ms to 390.2 ms. Our index remains at 0.59–0.74 ms across $k=1$ to $k=500$ stores and finishes $k=10{,}000$ single-product grants in **1.72 ms** (134 buffers).
- **Page size and cursor depth ($P$):** For a regional manager at 1,000,000 rows, page 1 (0.588 ms, 137 buffers) and keyset cursor page 5 (0.576 ms, 140 buffers) cost the same ($O(1)$ cursor continuation), while a 10x larger page ($P=200$) scales cleanly in $P$ (4.446 ms, 1,299 buffers).

**Table 5. Multi-axis scaling across table size $N$, hierarchy depth $D$, grant count $k$, and page/cursor size $P$.**

| Axis | Setting | Workload | Plain RLS | GiST (ms) | GiST (bufs) |
| --- | --- | --- | ---: | ---: | ---: |
| Size $N$ ($D=6$) | $N = 10\text{k}$ | Uniform store / Mid-tree far | 30.5 ms / 144.3 ms | 0.438 / 0.371 | 106 / 87 |
| Size $N$ ($D=6$) | $N = 100\text{k}$ | Uniform store / Mid-tree far | 360.3 ms / 1,863.4 ms | 0.529 / 0.442 | 142 / 109 |
| Size $N$ ($D=6$) | $N = 1\text{M}$ | Uniform store / Mid-tree far | 3,852.0 ms / 20,493.3 ms | 0.614 / 0.906 | 165 / 498 |
| Depth $D$ ($N\approx 100\text{k}$) | $D = 3$ | Uniform store / Mid-tree far | --- | 0.543 / 0.427 | 159 / 130 |
| Depth $D$ ($N\approx 100\text{k}$) | $D = 6$ | Uniform store / Mid-tree far | --- | 0.529 / 0.442 | 142 / 109 |
| Depth $D$ ($N\approx 100\text{k}$) | $D = 12$ | Uniform store / Mid-tree far | --- | 0.482 / 0.451 | 149 / 114 |
| Fan-out $k$ ($N=1\text{M}$) | $k = 1 / 10 / 50$ stores | First page ($P=20$) | --- | 0.617 / 0.735 / 0.742 | 165 / 204 / 132 |
| Fan-out $k$ ($N=1\text{M}$) | $k = 100 / 200 / 500$ stores | First page ($P=20$) | --- | 0.589 / 0.722 / 0.621 | 128 / 123 / 112 |
| Fan-out $k$ ($N=1\text{M}$) | $k = 10{,}000$ products | First page ($P=20$) | --- | **1.723** | **134** |
| Pagination ($N=1\text{M}$) | Region manager | $P=20$ p.1 / p.5 / $P=200$ | --- | 0.588 / 0.576 / 4.446 | 137 / 140 / 1,299 |

[Chart fansweep, Figure 7: Grant fan-out scaling from 1 to 10,000 grants on 1,000,000 products (log-log scale). Ancestor projections degrade linearly to 390.2 ms; our sorted GiST index stays below 2 ms across four orders of magnitude.]

### 7.5 Storage, Build Time, Writes, Moves, and Concurrency

Table 6 reports storage and write costs across all five datasets. At 1,000,000 products (depth 6), our GiST index occupies **124.50 MB**—2.07x a plain `(price, id)` B-tree (60.17 MB) and **5.67x smaller** than the 706 MB `(Price, Id)` ancestor projection of [@projections]—and builds in **20.98 s** (**2.62x faster** than projections' 55 s). Quadrupling tree depth from $D=3$ to $D=12$ at 100,000 rows grows index size by only 1.79x (9.98 to 17.82 MB), whereas ancestor projections grow linearly by 4x. Single-row inserts take 3.41 ms at 1,000,000 rows (versus 5.7 ms for projections), moving a 2,000-product region completes in 367.3 ms (versus 501.0 ms for projections), and 8 concurrent workers inserting into distinct stores sustain 1,436–1,850 rows/s across every dataset.

Each of the design choices in Sections 4.4 and 6 contributed measurably to these numbers when evaluated in isolation. Enabling bottom-up sorted construction and custom selectivity cut 1,000,000-row index size by 35.7% (193.6 to 124.5 MB), reduced $k=10{,}000$ single-product latency 35x (59.79 to 1.67 ms), and removed the small-table (10,000-row Administrator: 139.5 to 0.38 ms) and large-page (100,000-row $P=200$: 19.5 to 4.45 ms) planner cliffs. Switching from full-ancestry to ancestor-only internal Bloom filters halved 1,000,000-row uniform-store buffers (311 to 165) and mid-tree far-end buffers (1,014 to 498, lowering latency from 2.26 to 0.91 ms). Replacing global metadata locking and `tail / 2` allocation with per-parent advisory locking, width-2 leaf gaps, and set-based subtree refresh raised 8-worker concurrency at 1,000,000 rows 5.2x (326 to 1,697 rows/s), cut 1,000-row transactional inserts 1.82x (2,097 to 1,150 ms), and sped up 2,000-product moves 1.68x (618 to 367 ms).

**Table 6. Storage, index build time, write latency, 8-worker concurrency, and subtree moves across all five datasets. For reference, a single 1M `(Price, Id)` ancestor projection occupied 706 MB, built in 55 s, inserted one row in 5.7 ms, and moved 2,000 products in 501.0 ms [@projections].**

| Dataset ($N$, $D$) | B-tree (MB) | GiST (MB) | Build (s) | 1-Row Ins (ms) | 1k-Tx Bulk (ms) | 8-Worker (rows/s) | Subtree Move (ms / rows) |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| 10,000 rows ($D=6$) | 0.62 | 1.27 | 0.14 | 5.78 | 1,791.0 | 1,435.8 | 40.1 (500) |
| 100,000 rows ($D=3$) | 6.03 | 9.98 | 1.76 | 4.15 | 1,151.8 | 1,849.7 | 43.8 (100) |
| 100,000 rows ($D=6$) | 6.03 | 12.48 | 1.81 | 3.39 | 1,217.1 | 1,645.0 | 128.9 (1,000) |
| 102,400 rows ($D=12$) | 6.17 | 17.82 | 2.73 | 5.59 | 1,290.6 | 1,755.5 | 184.3 (1,600) |
| 1,000,000 rows ($D=6$) | 60.17 | **124.50** | **20.98** | **3.41** | 1,149.5 | **1,696.6** | **367.3** (2,000) |

### 7.6 Threats to Validity

All measurements ran on one laptop with warm buffer caches. Under cold storage, the hardware-independent buffer counts (498 buffers versus 4.9 million buffers) predict an even wider advantage over plain RLS. Comparisons to ancestor-partitioned projections cite published PostgreSQL 16 medians from [@projections] on the identical 1,000,000-row hierarchy rather than re-running that ORM library on PostgreSQL 17; minor version differences cannot account for 15x–226x latency gaps or a 5.67x index-size gap. Our synthetic workloads use uniform prices and balanced fan-out; skewed ownership (such as one large store holding half the catalog) reduces distinct ancestors per price page and lowers Bloom load, whereas concurrent inserts targeting a single hot parent store still serialize on that parent's advisory lock.

---

## 8. Related Work

**Database-native scoped RBAC.** Classic RBAC96 [@sandhu96] and the NIST RBAC standard [@ferraiolo01] organize *roles* hierarchically over flat resources. ROBAC [@robac], resource-hierarchy RBAC [@rrbac], and Azure RBAC [@azure-overview] attach role assignments to nodes of a hierarchy. SHRBAC [@shrbac] enforced scoped RBAC inside SQL through an inline ancestor walk, and ancestor-partitioned projections [@projections], [@sqlos] accelerated sorted pagination by materializing one sorted copy per ancestor. Our index removes the $O(D)$ storage/write multiplier, removes the $O(k \cdot P)$ high-fan-out slowdown, and enforces access inside PostgreSQL's mandatory security boundary.

**Multi-tenant filtered search indexing.** The closest algorithmic relative in the database literature is **Curator** [@curator], an in-memory multi-tenant vector index that places per-tenant Bloom filters inside internal nodes of a shared clustering tree so filtered nearest-neighbor search can skip irrelevant subtrees. Our index shares the intuition of internal-node membership filters, but addresses three different relational problems: (i) multi-level *hierarchies* rather than flat tenant IDs, where full-ancestry hashing saturates upper filters and motivates ancestor-only encoding with parent-probe mapping; (ii) *exact* sorted keyset pagination with interval subtraction for inactive subtrees and connection scope ceilings; and (iii) crash-safe, WAL-logged, MVCC PostgreSQL GiST storage integrated with `FORCE ROW LEVEL SECURITY`.

**Authorization services, policy compilers, and RLS.** Zanzibar [@zanzibar], OpenFGA [@openfga-config], [@openfga-disc], and SpiceDB [@authzed-list] serve fast point checks over arbitrary relationship graphs, while list endpoints return unordered sets subject to result caps and deadlines. AuthZed Materialize [@authzed-materialize] and Auth0 FGA [@auth0-search] stream precomputed user-object permissions asynchronously into the application database, trading ACID consistency for native SQL sorting. Policy compilers such as Oso [@oso], Cerbos [@cerbos], and OPA [@opa], along with PostgreSQL RLS [@stonebraker], [@pg-rls], [@supabase], translate policies into SQL `WHERE` predicates—which remain subject to the scan-versus-sort trade-off of Section 2.3 without a subtree-aware index.

**GiST and tree encodings.** Hellerstein et al. introduced GiST [@hellerstein95], and PostgreSQL added kNN priority-queue ordering (`<->`) and bottom-up `sortsupport` bulk loading [@pg-gist]. Euler tour / nested intervals [@dietz82], [@tropashko] and closure tables [@karwin] keep subtrees contiguous along the *tree* axis, but not along application *sort* axes. Our index bridges both inside one balanced search tree.

---

## 9. Limitations and Future Work

Four boundaries mark natural areas for future work:

- **Sort key types.** Each index key currently stores one IEEE-754 `float8` sort value plus a 64-bit tie-breaker (`id`). Numeric prices, timestamps, and scores map directly; lexicographic text columns or multi-column composite sort keys require either an order-preserving 64-bit prefix encoding or variable-length sort bounds in internal summaries.
- **Very deep hierarchies and larger tables.** Hierarchies deeper than 16 levels set the saturation flag and fall back cleanly to Euler-only pruning (keeping zero false negatives at higher mid-tree scan cost). At 10M+ rows with high container diversity per price slice, wider internal Bloom filters (e.g., 8,192 bits) can keep upper tree levels unsaturated further.
- **Selective orthogonal SQL filters.** When a query combines a sparse hierarchical grant with a rare non-hierarchical predicate (such as `WHERE category = 'clearance'`), the GiST index skips unauthorized subtrees quickly but still checks the category filter on authorized rows. Composite key designs or cost-based switching between equality B-trees and GiST kNN are open extensions.
- **Massive subtree moves and single-parent hotspots.** Moving a 2,000-product region takes 367 ms; moving a 200,000-product division scales linearly as $O(N_x \log N)$ and is best run as an online batch. Likewise, per-parent advisory locking eliminates contention across distinct stores while serializing concurrent inserts targeting the same parent store.

---

## 10. Conclusion

Under scoped role-based access control over a resource hierarchy, sorted pagination collides with standard single-dimension indexes: plain PostgreSQL Row-Level Security scans up to $N$ rows in sort order (taking over 20 seconds on 1,000,000 products), while duplicating every row under every ancestor multiplies storage and write work by tree depth $D$ and degrades linearly with grant count $k$. Combining sparse 64-bit Euler interval algebra with a single-copy, sort-partitioned GiST index whose internal pages store both an Euler interval bound and an ancestor-only Bloom filter allows PostgreSQL to skip unauthorized subtrees in constant time under mandatory `FORCE ROW LEVEL SECURITY`. On 1,000,000 products, sorted pages complete in 0.38–0.91 ms (up to 52,600x faster than plain RLS), stay flat across depths 3 to 12 and up to 10,000 individual grants, use 5.7x less index space than ancestor projections, and sustain 1,697 concurrent inserts per second.

---

## AI Disclosure

In accordance with IEEE policy, the author discloses that AI tools (Google Gemini and Anthropic Claude) were used to assist with implementation, benchmarking automation, diagram generation, and manuscript editing. The architectural decisions, experimental design, and technical claims are the work of the author.

---

## References

[@sandhu96] R. Sandhu, E. J. Coyne, H. L. Feinstein, and C. E. Youman, "Role-Based Access Control Models," *IEEE Computer*, vol. 29, no. 2, pp. 38–47, 1996.

[@ferraiolo01] D. F. Ferraiolo, R. Sandhu, S. Gavrila, D. R. Kuhn, and R. Chandramouli, "Proposed NIST Standard for Role-Based Access Control," *ACM Trans. Information and System Security*, vol. 4, no. 3, pp. 224–274, 2001.

[@azure-overview] Microsoft, "What is Azure role-based access control (Azure RBAC)?," Microsoft Learn. https://learn.microsoft.com/en-us/azure/role-based-access-control/overview (accessed Dec. 2026).

[@azure-scope] Microsoft, "Understand scope for Azure RBAC," Microsoft Learn. https://learn.microsoft.com/en-us/azure/role-based-access-control/scope-overview (accessed Dec. 2026).

[@zanzibar] R. Pang, R. Caceres, M. Burrows, Z. Chen, P. Dave, N. Germer, A. Golynski, K. Graney, N. Kang, L. Kissner, J. L. Korn, A. Parmar, C. D. Richards, and M. Wang, "Zanzibar: Google's Consistent, Global Authorization System," in *Proc. USENIX ATC*, pp. 33–46, 2019.

[@openfga-parent] OpenFGA, "Parent-Child Objects," OpenFGA Documentation. https://openfga.dev/docs/modeling/parent-child (accessed Dec. 2026).

[@authzed-list] AuthZed, "Protecting a list endpoint," SpiceDB Documentation. https://authzed.com/docs/spicedb/modeling/protecting-a-list-endpoint (accessed Dec. 2026).

[@pg-rls] PostgreSQL Global Development Group, "Row Security Policies," PostgreSQL 17 Documentation. https://www.postgresql.org/docs/17/ddl-rowsecurity.html

[@projections] R. Slaney, "Sorted Pagination of Authorized Rows in Hierarchical Role-Based Access Control," Technical Report / Preprint (SqlOS 11.0.0), Oct. 2026. https://github.com/ross-slaney/sqlos

[@hellerstein95] J. M. Hellerstein, J. F. Naughton, and A. Pfeffer, "Generalized Search Trees for Database Systems," in *Proc. 21st Int. Conf. Very Large Data Bases (VLDB)*, pp. 562–573, 1995.

[@dietz82] P. F. Dietz, "Maintaining Order in a Linked List," in *Proc. 14th Annu. ACM Symp. Theory of Computing (STOC)*, pp. 122–127, 1982.

[@tropashko] V. Tropashko, "Nested Intervals Tree Encoding in SQL," *arXiv:cs/0402051*, 2004.

[@bloom70] B. H. Bloom, "Space/Time Trade-offs in Hash Coding with Allowable Errors," *Commun. ACM*, vol. 13, no. 7, pp. 422–426, 1970.

[@shrbac] R. Slaney, "Database-Native Authorization for Human and Autonomous Principals: The SHRBAC Model," in *Proc. IEEE COMPSAC*, 2026.

[@ambitdb] R. Slaney, "AmbitDB (pg_ambit)," PostgreSQL extension, Genius Technology, Inc., 2026. https://github.com/ross-slaney/ambitdb

[@robac] Z. Zhang, X. Zhang, and R. Sandhu, "ROBAC: Scalable Role and Organization Based Access Control Models," in *Proc. CollaborateCom*, 2006.

[@rrbac] N. Solanki et al., "Resource and Role Hierarchy Based Access Control for Resourceful Systems," in *Proc. IEEE COMPSAC*, pp. 396–401, 2018.

[@sqlos] R. Slaney, "SqlOS," open-source library (MIT license), version 11.0.0, Oct. 2026. https://github.com/ross-slaney/sqlos

[@curator] Y. Jin, Y. Wu, W. Hu, B. M. Maggs, X. Zhang, and D. Zhuo, "Curator: Efficient Indexing for Multi-Tenant Vector Databases," *arXiv:2401.07119*, 2024.

[@openfga-config] OpenFGA, "Configuration," OpenFGA Documentation (listObjectsDeadline, listObjectsMaxResults). https://openfga.dev/docs/getting-started/setup-openfga/configuration (accessed Dec. 2026).

[@openfga-disc] OpenFGA maintainers, reply on ListObjects pagination, OpenFGA GitHub discussion 105, Jan. 2023. https://github.com/orgs/openfga/discussions/105

[@authzed-materialize] AuthZed, "AuthZed Materialize," AuthZed Documentation. https://authzed.com/docs/authzed/concepts/authzed-materialize (accessed Dec. 2026).

[@auth0-search] Auth0, "Search with permissions," Auth0 FGA Documentation. https://docs.fga.dev/integration/advanced/search-with-permissions (accessed Dec. 2026).

[@oso] Oso, "Local Authorization," Oso Documentation. https://www.osohq.com/docs/develop/facts/local-authorization (accessed Dec. 2026).

[@cerbos] Cerbos, "Filtering resources by permission," Cerbos Documentation. https://docs.cerbos.dev/cerbos/latest/recipes/filtering-resources (accessed Dec. 2026).

[@opa] Open Policy Agent, "Data Filtering," OPA Documentation. https://www.openpolicyagent.org/docs/filtering/ (accessed Dec. 2026).

[@stonebraker] M. Stonebraker and E. Wong, "Access Control in a Relational Data Base Management System by Query Modification," in *Proc. ACM Annual Conf.*, pp. 180–187, 1974.

[@supabase] Supabase, "Row Level Security performance," Supabase Documentation. https://supabase.com/docs/guides/database/postgres/row-level-security-performance (accessed Dec. 2026).

[@pg-gist] PostgreSQL Global Development Group, "GiST Indexes," PostgreSQL 17 Documentation. https://www.postgresql.org/docs/17/gist.html

[@karwin] B. Karwin, "Moving Subtrees in Closure Table Hierarchies," Percona Blog, Feb. 2011. https://www.percona.com/blog/moving-subtrees-in-closure-table/
