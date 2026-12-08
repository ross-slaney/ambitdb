# Subtree-Aware GiST Indexing and In-Engine Enforcement for Hierarchical Role-Based Access Control in PostgreSQL

Ross Slaney

**Abstract.** In hierarchical role-based access control (RBAC), permissions assigned at a resource in a tree apply to every active resource beneath it, so a regional manager may view every product in a region's stores while a store manager may view only one store. Earlier work enforced this model inside a relational database as an inline SQL predicate (SHRBAC) and accelerated sorted pagination with ancestor-partitioned index projections, which copy every row once under each active ancestor in sort order. Projections bound single-scope page reads independently of table size, but they leave three open problems: they multiply storage and write work by the hierarchy depth $D$ for every indexed sort order (706 MB per index at 1,000,000 products and depth 6), they degrade linearly as $O(k \cdot P)$ when a caller holds $k$ separate grants (390.2 ms for 10,000 single-product grants), and they rely on an application-level object-relational mapper rather than a mandatory database security boundary. This paper introduces AmbitDB (`pg_ambit`), a PostgreSQL C extension that solves all three problems with one physical index entry per row. AmbitDB encodes the resource hierarchy with sparse 64-bit Euler tour intervals so that effective authorization—combining positive grants, role scope ceilings, and deactivated subtrees—reduces to exact sorted interval algebra. It then stores a single subtree-aware Generalized Search Tree (GiST) index per sort ordering whose internal nodes partition rows strictly by sort key while carrying both an Euler bounding box and a 4,096-bit ancestor-only Bloom filter. During best-first kNN traversal, PostgreSQL visits subtrees in exact sort order and prunes unauthorized subtrees in $O(1)$ without touching their leaves or heap pages. Omitting each leaf row's own high-cardinality identifier from internal Bloom filters prevents Level-2 filter saturation while preserving zero false negatives by mapping leaf-level grants to parent probes. Every query executes under mandatory `FORCE ROW LEVEL SECURITY` and a tamper-proof C-memory delegate principal cleared on every transaction boundary. Across a five-dataset multi-axis benchmark spanning table sizes $N \in \{10\text{k}, 100\text{k}, 1\text{M}\}$, depths $D \in \{3, 6, 12\}$, grant fan-outs $k \in [1, 10{,}000]$, and page sizes $P \in \{20, 200\}$, AmbitDB serves 1,000,000-product sorted pages in 0.38–0.91 ms (up to 52,636x faster than plain PostgreSQL RLS and 15–37x faster than projections), serves $k=10{,}000$ single-product grants in 1.72 ms (226x faster than projections), uses 124.5 MB per index (5.67x smaller than a projection), and sustains 1,697 concurrent inserts/s under per-parent advisory locking. Controlled ablation confirms that Euler bounding boxes alone fail on adversarial mid-tree far-end stores (62.74 ms, 12,117 buffers), whereas adding ancestor-only Bloom filters cuts buffers by 24x and latency by 84x to 0.75 ms.

---

## 1. Introduction

Every multi-tenant or enterprise application eventually faces the same everyday question: *given the person or autonomous agent making this request, show the first 20 rows they are allowed to see, sorted by price, date, or priority.* When an application's data lives in a hierarchy—products inside stores, stores inside regions, regions inside chains, chains inside divisions—authority attaches to nodes of that tree. A regional manager assigned the *Manager* role at region R1 inherits access to every store and product beneath R1; a store manager assigned the same role at store S2 inherits access only to S2; and if store S2 closes and is deactivated, inheritance stops at S2 so even the regional manager no longer reaches S2's products.

This scoped hierarchical RBAC model is widely deployed in cloud platforms such as Azure RBAC [@azure-overview], [@azure-scope] and in relationship-based authorization services such as Google Zanzibar [@zanzibar], OpenFGA [@openfga-parent], and SpiceDB [@authzed-list]. Two earlier papers developed database-native enforcement for this model inside an application's own relational database. The first paper introduced SHRBAC [@shrbac], which stores the resource tree, roles, and grants alongside application tables and enforces authorization via an inline SQL predicate that walks up the ancestor chain. That paper proved soundness and completeness and showed that checking a single row is fast—under 1.5 ms on a 1.5-million-resource hierarchy.

Listing sorted pages of authorized rows, however, exposes a fundamental collision that we call the **two-dimension trap**. A paginated list depends on two independent dimensions: *who is allowed to see a row* (determined by where the row sits in the resource tree) and *where the row belongs on screen* (determined by the sort column, such as price). Standard B-tree indexes order a table along one dimension at a time. If the database scans the price index in order and checks each row's permission (as plain PostgreSQL Row-Level Security and basic SHRBAC do), a store manager whose 100 products are interleaved among 1,000,000 products must inspect roughly 185,000 rows to assemble a single page of 20. Worse, if a manager's products happen to be expensive—sitting at the far end of the price order—the database scans and discards more than 980,000 unauthorized rows (over 20 seconds on PostgreSQL 17) before returning the first page. Conversely, if the database first collects all rows beneath the caller's authorized subtrees and sorts them afterwards, a chain or division manager with 20,000 to 200,000 authorized rows must materialize and sort all of them just to display the first 20.

Our second paper [@projections] broke this scan-versus-sort impasse using *ancestor-partitioned index projections*. For every indexed sort order, a projection stores a physical copy of each row under every active ancestor of its resource, sorted by the index key within each ancestor. A single-scope caller then seeks directly into their granted ancestor's sorted range and reads 20 entries, cutting a store manager's page on PostgreSQL from 8,420 ms to 22.6 ms and a far-end chain manager's page from 44,208 ms to 16.4 ms.

Ancestor-partitioned projections prove that table-size-independent sorted pagination is achievable inside SQL, but their design leaves three practical and architectural limitations unresolved:

1. **Depth-multiplied storage and write amplification.** Storing one copy of every row under each of its $D+1$ ancestors multiplies index storage and write work by $O(D)$ per sort order. At 1,000,000 products and depth $D=6$, the `(Price, Id)` projection alone occupies 706 MB (nearly 12x a plain B-tree), three projected orderings consume 2,122 MB, and every single product insert writes 18 projection rows [@projections].
2. **Linear slowdown with grant fan-out ($O(k \cdot P)$).** Because a projection partitions entries by ancestor, a caller who holds $k$ separate minimal scopes must execute $k$ separate range seeks and merge up to $k \cdot P$ entries. When an auditor, partner, or autonomous agent holds 10,000 direct grants on individual products, projection latency jumps to 390.2 ms—more than five times slower than simply scanning the table in sort order [@projections].
3. **Application-layer trust boundary.** Implementing projections inside an ORM library [@sqlos] leaves raw SQL connections, PostgREST endpoints, analytics clients, and autonomous AI agents outside the maintenance and security boundary: bypassing the ORM can both stale the projections and sidestep authorization checks altogether.

This paper resolves all three limitations inside PostgreSQL itself. Rather than duplicating rows once per ancestor in external shadow tables, **AmbitDB** (`pg_ambit`) stores **one physical index entry per row** inside a custom **Generalized Search Tree (GiST)** index [@hellerstein95]. The key insight is simple enough to teach in an undergraduate data structures course: we organize the GiST tree *strictly by sort order*—just like a B-tree—so every internal node covers a contiguous range of prices, and we annotate each internal node with two compact summaries of *which subtrees appear anywhere below it*: an Euler interval bounding box `[min_tin, max_tin]` and a 4,096-bit **ancestor-only Bloom filter**. When a user requests a sorted page, PostgreSQL runs a best-first priority-queue search (`kNN-GiST`) ordered by price. Before descending into any internal subtree, PostgreSQL checks those two summaries in constant time; if none of the caller's authorized subtrees appear inside that price bucket, **the entire subtree is discarded without reading a single child page or table row**.

Building a working prototype of this idea revealed a subtle trap that makes a naive Bloom-annotated GiST fail at scale, along with three systems-level bottlenecks that only surface under multi-axis testing. First, inserting every leaf row's own identifier into internal Bloom filters saturates Level-2 internal nodes past 85% bit density at 1,000,000 rows, disabling pruning precisely where mid-tree stores need it most; switching to *ancestor-only* internal Bloom filters cuts Level-2 load nearly in half and restores pruning while preserving zero false negatives. Second, PostgreSQL's generic containment selectivity (`0.001`) tricked the query planner into abandoning streaming GiST kNN for a `Bitmap Index Scan + Sort` on small tables and large page sizes—a 368x performance cliff fixed by a custom selectivity estimator and bottom-up `sortsupport` bulk loading. Third, naive global locking and exponential interval splitting collapsed concurrent write throughput across independent stores—fixed with per-parent advisory locks, width-2 leaf interval allocation, and set-based subtree refreshes.

This paper makes four contributions:

- **Subtree-aware GiST indexing with ancestor-only Bloom filters (Section 3).** We combine sparse 64-bit Euler interval algebra $(\mathrm{Grants} \cap \mathrm{Scope}) \setminus \mathrm{Deactivated}$ with a sort-partitioned GiST kNN index whose internal nodes carry both `[min_tin, max_tin]` and an ancestor-only 4,096-bit Bloom filter, storing one physical entry per row instead of $D+1$ copies. We explain both the intuition and the exact zero-false-negative probe mapping for direct leaf grants.
- **Correctness proofs and multi-axis complexity bounds (Section 4).** We prove that ancestor-only Bloom pruning has zero false negatives (Theorem 1), that mandatory `FORCE ROW LEVEL SECURITY` guarantees exact authorized pagination (Theorem 2), and we establish Big-O scaling across table size $N$, depth $D$, selectivity $\sigma$, position, grant fan-out $k$, and page size $P$ (Theorem 3).
- **Mandatory in-engine enforcement and four systems optimizations (Section 5).** We present the C architecture of `pg_ambit`—including tamper-proof C-memory delegate principals, transaction/savepoint callbacks, `ProcessUtility` and `Executor` hooks, `sortsupport` sorted bulk builds, custom selectivity estimation, and per-parent concurrent write locking—all sharing one ACID MVCC snapshot.
- **Reproducible multi-axis evaluation and controlled ablation (Section 6).** On five deterministic datasets up to 1,000,000 products and depth 12, we measure every axis ($N, D, \sigma/\text{position}, k, P$, writes, moves, and 8-worker concurrency), track the incremental gain of each optimization stage, and run a controlled pruning ablation proving why *both* Euler bounds and ancestor-only Bloom filters are essential.

Section 2 introduces the running example and Euler interval algebra. Section 7 situates AmbitDB against SHRBAC, projections, multi-tenant vector indexing (Curator), external authorization services, and RLS. Section 8 discusses limitations and future work, and Section 9 concludes.

---

## 2. Background and Running Example

To keep every data structure concrete before introducing formal notation, we carry forward the exact retail example from [@projections] and extend it with a deactivated store so every edge case of hierarchical authorization is visible on one diagram.

### 2.1 The Retail Hierarchy and Grants

Fig. 1(a) shows a six-level retail hierarchy: `root` contains division `D1`, which contains chain `C1`, which contains regions `R1` and `R2`. Region `R1` holds stores `S1` and `S2`; region `R2` holds store `S3`. Six products sit beneath those stores: `p1` (price 3) and `p2` (price 9) in `S1`; `p3` (price 5) and `p4` (price 7) in `S2`; and `p5` (price 1) and `p6` (price 2) in `S3`. In our 1,000,000-product benchmark (Section 6), every product is itself a leaf resource node beneath its store, matching the full six-level hierarchy (`root -> division -> chain -> region -> store -> product`).

Three principals illustrate typical enterprise access patterns (Table 1):

- **Maria** holds the *Manager* role (carrying *view products* and *change prices*) at region `R1`. When all stores are active, she inherits access to `S1` and `S2` (`p1`–`p4`). When store `S2` is closed and marked inactive, inheritance stops at `S2`, so Maria can see only `S1` (`p1, p2`).
- **Lee** holds *Viewer* at `R1` and *Manager* at `S2`. For *view products*, Lee's grant at `R1` already covers `S2`; for *change prices*, only `S2` qualifies.
- **Sam** is an auditor holding *Viewer* at two stores in separate regions, `S2` and `S3`, and holding no write permissions.

**Table 1. Running example principals, grants, and effective Euler intervals when store S2 [200, 350] is active vs. closed.**

| Principal | Grants | All active | S2 closed |
| --- | --- | --- | --- |
| Maria | Manager at R1 | [30, 400] (p1–p4) | [30, 199], [351, 400] (p1, p2) |
| Lee | Viewer R1; Mgr S2 | [30, 400] (p1–p4) | [30, 199], [351, 400] (p1, p2) |
| Sam | Viewer S2, S3 | [200, 350], [420, 600] | [420, 600] (p5, p6) |

In addition to users and groups, AmbitDB supports *role-level scope ceilings* for database connections and autonomous agents: a PostgreSQL database role registered in `ambit.db_roles` can be pinned to an `allowed_scope` resource (such as a single store or region), capping every query on that connection to the intersection of the user's grants and the role's scope ceiling even if the underlying user holds broader grants.

### 2.2 Euler Tour Intervals: Turning a Tree into Number Lines

Checking whether product `p1` lies beneath region `R1` by walking parent pointers requires up to $D$ database lookups per row. An old and elegant idea from graph theory—the **Euler tour** (or depth-first entry/exit numbering [@dietz82], [@tropashko])—replaces tree walking with a single numeric range comparison.

Imagine walking around the outside of the tree in Fig. 1(a), keeping a running counter. When we first enter a node $x$, we record its entry time $\mathrm{tin}(x)$; after visiting every descendant of $x$ and leaving $x$, we record its exit time $\mathrm{tout}(x)$. Because every descendant is entered after $x$ and exited before $x$, one elementary invariant holds for every pair of nodes $x$ and $r$:

$$r \text{ is in the subtree of } x \iff \mathrm{tin}(x) \le \mathrm{tin}(r) \le \mathrm{tout}(x).$$

Rather than numbering consecutively ($1, 2, 3, \ldots$)—which would force renumbering the entire tree on every insert—AmbitDB allocates coordinates across a sparse 62-bit integer space $[1, 2^{62}]$ (over $4.6 \times 10^{18}$ positions). Each new subtree receives a wide gap so ordinary inserts allocate an interval inside their parent's free tail in $O(1)$ without moving existing siblings.

Now watch what happens when we express hierarchical RBAC with intervals. Let $G^+(p, \mathit{perm}, t)$ be the union of intervals $[\mathrm{tin}(x), \mathrm{tout}(x)]$ for every resource $x$ where caller $p$ (or an active group of $p$) holds an active grant carrying $\mathit{perm}$ at time $t$. Let $I_{\mathrm{scope}}$ be the role's scope-ceiling interval (or $[1, 2^{62}]$ if unscoped), and let $\mathcal{D}$ be the set of currently deactivated resources. Then the caller's exact effective authorization set is a pure **interval algebra expression**:

$$\begin{aligned}
\mathcal{A}(p, \mathit{perm}, t) = {} & \Bigl(\bigcup_{x \in G^+} [\mathrm{tin}(x), \mathrm{tout}(x)] \cap I_{\mathrm{scope}}\Bigr) \\
& \setminus \bigcup_{d \in \mathcal{D}} [\mathrm{tin}(d), \mathrm{tout}(d)].
\end{aligned}$$

Fig. 1(b) illustrates this subtraction on Maria's grant at `R1 [30, 400]` when store `S2 [200, 350]` is closed. Subtracting `[200, 350]` from `[30, 400]` splits it cleanly into two sorted, disjoint closed intervals: `[30, 199]` and `[351, 400]`. Checking *any* product row $r$ now requires zero tree walks and zero joins: we simply binary-search $\mathrm{tin}(r)$ inside the sorted array $\mathcal{A}$ in $O(\log |\mathcal{A}|)$ CPU nanoseconds! Equally important, deactivating `S2` or revoking a grant takes $O(1)$ time and touches **zero product rows**—unlike ancestor-partitioned projections, which must delete and later re-insert every product entry beneath a deactivated subtree [@projections].

![Figure 1. The running example encoded with Euler tour intervals. (a) Every resource carries an entry/exit interval [tin, tout]; store S2 [200, 350] is deactivated. (b) Maria's effective access set A is computed by subtracting deactivated intervals from her active grant union, yielding sorted disjoint intervals checked in O(log |A|) time without walking the tree.](figures/euler-intervals.svg)

### 2.3 Why Euler Intervals Alone Are Not Enough: The Mid-Tree Far-End Trap

If checking one row takes nanoseconds via binary search over $\mathcal{A}$, why not stop there? Because fast row checking does not fix the **two-dimension trap** during sorted pagination. Fig. 2(a) shows what happens on our 1,000,000-product table when a manager of `store:5000` (whose 100 products happen to carry premium prices at the upper end of the price range) executes `SELECT ... ORDER BY price, id LIMIT 20` under plain PostgreSQL RLS. Even with an $O(\log |\mathcal{A}|)$ check, the B-tree on `(price, id)` forces PostgreSQL to read, fetch, and discard **983,659 unauthorized products** (4,925,935 buffer hits, 20.5 seconds) before reaching the store's first product.

A natural first attempt at a custom spatial/GiST index is to index each row by its two coordinates—`(price, tin)`—so that every internal page summarizes its children with a 2D bounding box: `[min_price, max_price]` and `[min_tin, max_tin]`. Now pause and test this idea against two different "far-end" callers on the 1,000,000-product table (Fig. 2(b)):

- **Case 1: High-tin tail grant (`chain:50`).** Chain 50 is the last chain in depth-first order, so its `tin` coordinates sit near the very top of the number line (`tin` in the top 2%). If chain 50's products are all expensive, then every cheap GiST internal page contains products only from chains `1..49`, whose `max_tin` stops *below* `chain:50`'s `min_tin`. The Euler bounding box `[min_tin, max_tin]` therefore misses `chain:50`, and the index prunes every cheap page cleanly.
- **Case 2: Mid-tree far-end store (`store:5000`).** Store 5,000 sits dead center in the Euler number line (`tin` near 50%). Suppose its 100 products are expensive, while the remaining 9,999 stores (`store:1..4999` and `store:5001..10000`) have uniform prices. Then **every single cheap GiST page** holds a random mix of products from low-numbered stores (small `tin`) and high-numbered stores (large `tin`). Its bounding box `[min_tin, max_tin]` therefore stretches from ~`store:1` all the way to ~`store:10000`—**swallowing `store:5000` on every single cheap page!**

As our controlled ablation in Section 6.4 confirms, an Euler-bounding-box-only GiST fails completely on `store:5000`, scanning 12,117 index buffers in 62.74 ms—virtually identical to having no authorization pruning at all (12,142 buffers, 63.93 ms). To skip those cheap pages in $O(1)$, each internal page needs to answer a *set-membership* question rather than just a *min/max range* question: **"Does any product inside this price bucket descend from `store:5000`?"** Answering that question compactly and with zero false negatives is the exact role of the **ancestor-only Bloom filter** introduced in Section 3.

![Figure 2. Two traps in hierarchical sorted pagination on 1,000,000 products. (a) Plain RLS scans the price B-tree and discards 983,659 rows (20.5 s) before reaching a mid-tree far-end store. (b) In a sort-ordered GiST, cheap pages mix low-tin and high-tin stores, so their Euler bounding box [min_tin, max_tin] overlaps store:5000 on every cheap page; only an ancestor Bloom filter prunes them.](figures/two-dim-trap.svg)

### 2.4 Formal Definitions and Notation

We formalize the problem using the notation of [@shrbac] and [@projections]. Resources form a rooted tree of depth at most $D$. For any resource $r$, $\mathrm{anc}(r) = (r, \mathrm{parent}(r), \ldots, \mathrm{root})$ denotes its full ancestor chain (with $|\mathrm{anc}(r)| \le D$), and $\mathrm{anc}^{+}(r)$ is the longest active prefix of $\mathrm{anc}(r)$ (empty if $r$ itself is inactive). Each principal $p$ resolves to $\mathrm{resolve}(p)$ containing $p$ and its active group memberships ($M = |\mathrm{resolve}(p)|$). A grant $(p', \mathit{role}, x, t_1, t_2)$ is active at time $t$ if $t \in [t_1, t_2]$.

**Definition 1 (Scoped Access Decision).** For principal $p$, database role scope ceiling $x_{\mathrm{scope}}$ (defaulting to $\mathrm{root}$), permission $\mathit{perm}$, resource $r$, and time $t$, $\mathrm{allowed}(p, x_{\mathrm{scope}}, \mathit{perm}, r, t)$ holds if and only if: (i) $x_{\mathrm{scope}} \in \mathrm{anc}^{+}(r)$, (ii) there exist $p' \in \mathrm{resolve}(p)$, $x \in \mathrm{anc}^{+}(r)$, and an active grant $(p', \mathit{role}, x, t_1, t_2)$ with $\mathit{perm} \in \mathrm{perms}(\mathit{role})$, and (iii) if $\mathit{perm}$ is restricted to a resource type, $r$ has that type.

Let $T$ be a protected application table of $N$ rows where each row $r \in T$ belongs to resource $\mathrm{res}(r)$ and carries a numeric sort value $s(r) \in \mathbb{R}$ (stored as IEEE-754 `float8`) and a unique 64-bit tie-breaker $\kappa(r) \in \mathbb{Z}_{64}$ (such as primary key `id`). The pair $K(r) = (s(r), \kappa(r))$ defines a strict total order over $T$ (ascending or descending).

**Definition 2 (Authorized Sorted Page).** Given a table $T$, optional SQL predicate $\varphi$, ordering direction $d \in \{\mathrm{ASC}, \mathrm{DESC}\}$, cursor $u = (s_u, \kappa_u)$ (or $\varnothing$ for page 1), page size $P$, caller $p$, role scope $x_{\mathrm{scope}}$, permission $\mathit{perm}$, and snapshot time $t$, the authorized page is the first $P$ rows $r \in T$ in direction $d$ over $K(r)$ such that $K(r)$ strictly follows $u$, $\varphi(r)$ holds, and $\mathrm{allowed}(p, x_{\mathrm{scope}}, \mathit{perm}, \mathrm{res}(r), t)$ holds.

Throughout the paper, $N$ is the table row count, $D$ is hierarchy depth, $V$ is the caller's authorized row count, $\sigma = V/N$ is selectivity, $G$ is the caller's active qualifying grant count, $k$ is the number of minimal granted scopes (after ancestor deduplication), and $P$ is page size.

---

## 3. Subtree-Aware GiST Indexing with Ancestor-Only Bloom Filters

### 3.1 What a GiST Index Is (in Plain Terms)

Most engineers know B-trees: every internal node stores split keys separating sorted ranges of values, so the database walks straight down a balanced tree to the target range. PostgreSQL's **Generalized Search Tree (GiST)** [@hellerstein95] generalizes a B-tree by separating *storage mechanics* from *search semantics*. PostgreSQL itself handles disk pages, write-ahead logging (WAL), crash recovery, MVCC visibility, and lock-coupled concurrent splits. A C extension only needs to supply six small callbacks:

1. `union`: given a page of child entries, build one summary key representing the whole page.
2. `penalty`: when inserting a new row, score how much each child's summary would expand so PostgreSQL picks the best branch.
3. `picksplit`: when a page overflows, partition its entries into left and right pages.
4. `sortsupport` (PostgreSQL `FUNCTION 11`): define a total sort order for bottom-up bulk index construction.
5. `consistent`: given an internal summary (or leaf) and a query, return `false` if *no matching row can possibly exist* inside that subtree.
6. `distance`: for kNN queries (`ORDER BY key <-> query LIMIT P`), return a **lower bound** on the sort distance of every row inside a subtree so PostgreSQL's built-in min-heap priority queue can visit subtrees in best-first order.

This six-function interface is the exact building block needed to resolve the two-dimension trap with **one physical index entry per row**.

### 3.2 Key Layout and Sort-Only Partitioning

For each indexed sort ordering on table $T$, AmbitDB stores a single column `ambit_key` of custom varlena type `ambit_key`, maintained automatically by a row trigger and indexed with `CREATE INDEX ... USING gist (ambit_key)`. Leaf and internal entries have distinct binary layouts:

- **Leaf entry (`AmbitKeyLeaf`, $32 + 8 \cdot n_{\mathrm{anc}}$ bytes):** stores `(sort_val, tie_key, tin, n_anc, anc_tins[0..n_anc-1])`, where `anc_tins[0] = tin(res(r))`, `anc_tins[1] = tin(parent(res(r)))`, ..., up to `tin(root)` (capped at `AMBIT_MAX_ANCESTORS = 16`, setting a flag `AMBIT_KEY_ANC_TRUNCATED` if a path is deeper). For our 6-level retail hierarchy, a leaf key is exactly 80 bytes—storing the entire ancestor chain inline in **one** tuple instead of six duplicate rows across a separate projection table.
- **Internal summary (`AmbitKeyInternal`, 568 bytes):** summarizes all leaves in its subtree with:
  1. exact sort bounds `[(min_sort, min_tie), (max_sort, max_tie)]`,
  2. exact Euler coordinate bounds `[min_tin, max_tin]`,
  3. a 4,096-bit (512-byte) Bloom filter `bloom[64]` using $h=3$ independent 12-bit probes derived from one 64-bit SplitMix64 hash of each ancestor `tin`, and
  4. a 1-byte `bloom_saturated` flag set to `1` whenever the filter exceeds 3,480 set bits (~85% density) or any descendant had a truncated ancestor chain.

Crucially, `penalty`, `picksplit`, and `sortsupport` organize the tree **strictly by `(sort_val, tie_key)`**, completely ignoring `tin` during tree partitioning. `sortsupport` sorts all leaf keys by `(sort_val, tie_key)` during `CREATE INDEX` to pack leaves bottom-up at ~90% page fill with zero sort-range overlap between sibling pages; dynamic inserts route by `sort_val` expansion (`penalty`) and split overflowed pages at the median `(sort_val, tie_key)` (`picksplit`). Consequently, every GiST subtree represents a clean, contiguous slice of the sort order—and every internal node is simply an annotated summary of *which hierarchy subtrees happen to have rows in that price slice*.

### 3.3 Best-First kNN Traversal with Three-Layer Pruning

To fetch a sorted, authorized page, an application writes ordinary SQL (with `FORCE RLS` also injecting the `@>` predicate transparently):

```sql
SELECT id, name, price
FROM bench.products
WHERE ambit_key @> ambit.auth_query('product.view')
ORDER BY ambit_key <-> ambit.auth_query('product.view'),
         id ASC
LIMIT 20;
```

The `STABLE` function `ambit.auth_query(perm, ...)` runs **once per query**, resolving the caller's principals, evaluating the exact interval algebra $(\mathrm{Grants} \cap \mathrm{Scope}) \setminus \mathrm{Deactivated}$, and packing the sorted disjoint intervals $\mathcal{A}$ together with the minimal scope probe array $S_{\mathrm{probe}}$ and optional keyset cursor `(cursor_val, cursor_id)` into a single compact `AmbitQuery` datum.

Algorithm 1 shows how PostgreSQL's kNN-GiST executor drives our `consistent` and `distance` callbacks. PostgreSQL maintains a min-heap priority queue ordered by `distance`: for ascending queries, `distance` returns `min_sort` on an internal node (an exact lower bound on all prices in that subtree) and `sort_val` on a leaf; for descending queries, it returns `-max_sort` and `-sort_val`. When popping an internal node, `consistent` applies three $O(1)$–$O(\log |\mathcal{A}|)$ filters in sequence:

1. **Layer 1 (Cursor exclusion):** If a keyset cursor is present and the node's entire `[(min_sort, min_tie), (max_sort, max_tie)]` range lies at or behind the cursor, return `false`.
2. **Layer 2 (Euler interval overlap):** If `[min_tin, max_tin]` falls outside `[min_auth_tin, max_auth_tin]`, or binary search finds no interval in $\mathcal{A}$ overlapping `[min_tin, max_tin]`, return `false`.
3. **Layer 3 (Ancestor-Only Bloom probe):** If Bloom probing is active (`|S_probe| <= 256`) and `!bloom_saturated`, probe `bloom` for each $s \in S_{\mathrm{probe}}$; if none hits, return `false`.

Only internal nodes passing all three layers have their child page fetched from shared buffers. On leaves, `consistent` performs exact cursor comparison and exact binary search of `leaf.tin` in $\mathcal{A}$, returning exact authorized rows directly in sort order until `LIMIT P` is satisfied.

<!-- algorithm: Subtree-aware GiST best-first pagination callbacks in AmbitDB. -->
```
ALGORITHM SubtreeAwareGiSTPage(root, q, P)
  // q = AmbitQuery(intervals A, probes S_probe, dir, cursor u)
  PQ <- min-heap containing (distance(root, q), root)
  out <- empty list
  WHILE PQ not empty AND |out| < P:
    (d, e) <- pop-min(PQ)
    IF e is a leaf entry:
      IF LeafConsistent(e, q): append e to out
    ELSE:  // e is an internal node
      IF NOT InternalConsistent(e, q): CONTINUE
      FOR EACH child c IN ReadPage(e.child_ptr):
        push(PQ, (Distance(c, q), c))
  RETURN out

FUNCTION InternalConsistent(in, q):
  IF q.has_cursor AND AllKeysAtOrBefore(in, q.u, q.dir): RETURN FALSE
  IF q.is_admin: RETURN TRUE
  IF |q.A| == 0: RETURN FALSE
  IF NOT IntervalOverlaps(in.min_tin, in.max_tin, q.A): RETURN FALSE
  IF q.use_bloom AND NOT in.bloom_saturated:
    FOR EACH s IN q.S_probe:
      IF BloomTest(in.bloom, s): RETURN TRUE
    RETURN FALSE
  RETURN TRUE

FUNCTION LeafConsistent(leaf, q):
  IF q.has_cursor AND KeyAtOrBefore(leaf, q.u, q.dir): RETURN FALSE
  IF q.is_admin: RETURN TRUE
  RETURN BinarySearch(q.A, leaf.tin)

FUNCTION Distance(entry, q):
  IF entry is leaf:
    RETURN -entry.sort_val IF q.desc ELSE entry.sort_val
  RETURN -entry.max_sort IF q.desc ELSE entry.min_sort
```

Fig. 3 traces Algorithm 1 on Lee's first page (`view products`, scope `{R1}`, `P = 2`). Root entry `N1` holds the cheapest prices (`1` and `2`), so the priority queue pops `N1` first. Its Bloom filter holds `{S3, R2, C1, D1, root}`—missing `R1`—so `N1` is pruned immediately without reading its leaf page (`p5, p6`). Next, `N2` (`price [3, 5]`) hits `R1`, descends, and returns `p1` and `p3`. Because two rows have been yielded, execution halts without ever reading `N3`.

![Figure 3. Best-first kNN traversal inside an AmbitDB GiST tree for Lee (view products, scope = {R1}, ORDER BY price ASC LIMIT 2). Internal entry N1 is popped first (lowest min_sort) and pruned in O(1) without reading its leaf page; N2 matches R1 and yields p1 and p3; N3 is never popped.](figures/gist-bloom-trace.svg)

### 3.4 The Ancestor-Only Bloom Filter (Why Dropping the Leaf's Own ID Doubles Pruning Depth)

Why did our initial GiST prototype (`00_baseline` through `02_writes_concurrency`) still touch 1,014 buffers on the 1,000,000-product `Far-end mid-tree store` query, whereas our final design touches only 498 buffers? The answer comes from an instructive back-of-the-envelope Bloom filter calculation.

With `sortsupport` bottom-up loading (~90% fill factor), each 8 KB GiST leaf page holds roughly 85–90 sorted products (at 80 bytes per leaf key plus tuple header), and each 8 KB internal page holds 13–14 internal entries (at 568 bytes each). A **Level-1** internal entry therefore summarizes ~85 leaves, while a **Level-2** internal entry (one level higher) summarizes $13 \times 85 \approx 1{,}100$ products!

Now count how many distinct keys get hashed into a Level-2 internal entry's 4,096-bit Bloom filter under two designs on our 1,000,000-product uniform-price retail tree (10,000 stores, 500 regions, 50 chains, 5 divisions, 1 root):

- **Naive full-ancestry Bloom:** inserts every `anc_tins[0..5]`, including `anc_tins[0]` (the leaf product's own unique `tin`). Across 1,100 products, that inserts **1,100 unique product `tin`s** plus ~1,040 distinct store `tin`s plus ~450 regions plus ~50 chains plus 6 upper nodes $\approx 2{,}650$ distinct keys! For a Bloom filter of $m = 4{,}096$ bits and $h = 3$ hash functions [@bloom70], the expected fraction of bits set is:
  $$f(n) = 1 - \left(1 - \frac{1}{m}\right)^{h n} \approx 1 - e^{-h n / m}.$$
  At $n = 2{,}650$, $f(2650) \approx 1 - e^{-3 \cdot 2650 / 4096} = 85.6\%$, which exceeds our 85% saturation threshold (`3,480 / 4,096`). Nearly every Level-2 internal entry therefore flips `bloom_saturated = 1` and cannot prune! PostgreSQL must descend into every Level-2 node and probe all 13 child Level-1 entries individually.
- **Ancestor-Only Internal Bloom:** omits `leaf.anc_tins[0]` whenever `leaf.n_anc > 1`, hashing only strict ancestors (`anc_tins[1..n_anc-1]`). Instantly, the 1,100 unique leaf product `tin`s disappear from every internal Bloom filter! Level-2 key load drops to $n \approx 1{,}550$, reducing expected fill to:
  $$f(1550) \approx 1 - e^{-3 \cdot 1550 / 4096} = 67.9\% < 85\%.$$
  Level-2 internal entries now stay **unsaturated**, pruning entire 1,100-row blocks one level higher in the GiST tree and cutting mid-tree far-end buffers in half (from 1,014 to 498)!

**How do we keep 0% false negatives for direct leaf grants?** Suppose a caller holds a direct grant on a single product `p3` (not on store `S2`). Because `tin(p3)` was omitted from internal Bloom filters, probing `bloom` for `tin(p3)` would falsely miss! AmbitDB solves this cleanly when building `S_probe` inside `ambit_compute_auth_set()`:

- Every permission carries an optional `target_type` (e.g., `product`). AmbitDB checks once per query whether `target_type` is a *strict leaf resource type* (no resource type lists it as an allowed parent).
- For each qualifying grant at resource $x$:
  - If `x.resource_type` differs from `target_type` (a container grant at store, region, chain, division, or root), $x$ is guaranteed to appear at index $k \ge 1$ in every descendant target row's `anc_tins`, so we emit `tin(x)`.
  - If `x.resource_type == target_type` and `target_type` is a strict leaf type (a direct grant on a product), every matching row is $x$ itself, whose `anc_tins[1]` is `parent_tin(x)` (if $x$ has a parent). We emit `parent_tin(x)`—and deduplicate probes! Notice the bonus: 100 direct product grants inside one store collapse into **one** store probe.
  - If the permission is untyped or self-referential (so a granted node $x$ could match both itself and descendants), we emit **both** `tin(x)` and `parent_tin(x)`.
- Finally, if the deduplicated probe array exceeds `AMBIT_MAX_BLOOM_SCOPES = 256` (as happens for $k = 10{,}000$ direct grants spread across thousands of stores), `ambit.auth_query()` clears `AMBIT_QFLAG_USE_BLOOM`. Why is disabling Bloom at $k > 256$ completely safe and fast? Because when a caller holds grants across more than 256 distinct containers, their selectivity $\sigma$ is already high—for example, $k = 500$ stores covers 5% of the table and $k = 10{,}000$ products covers 1%—so streaming kNN hits 20 matching rows inside the very first few leaf pages in under 2 ms without paying any per-grant probe loop!

---

## 4. Correctness and Complexity Analysis

### 4.1 Zero False Negatives of Ancestor-Only Bloom Pruning

**Theorem 1 (Zero False Negatives).** *Let $r \in T$ be a row whose `AmbitKeyLeaf` resides in the GiST subtree rooted at internal entry $u$, and suppose $r$ satisfies Definition 1 for query $q$ and follows cursor $u_q$. Then `InternalConsistent(u, q)` returns `true`.*

*Proof.* We verify each pruning gate in Algorithm 1. First, because $u$ summarizes the exact min/max of `(sort_val, tie_key)` over all leaves in its subtree and $K(r)$ strictly follows cursor $u_q$, at least one extreme of $u$ strictly follows $u_q$, so Layer 1 passes. Second, if `q.is_admin`, `InternalConsistent` returns `true` immediately; otherwise, because $r$ satisfies Definition 1, $\mathrm{tin}(\mathrm{res}(r))$ belongs to some active grant interval inside $I_{\mathrm{scope}}$ and outside every deactivated interval, so $\mathrm{tin}(\mathrm{res}(r)) \in \mathcal{A}$. Since $u.\mathrm{min\_tin} \le \mathrm{tin}(\mathrm{res}(r)) \le u.\mathrm{max\_tin}$, the interval $[u.\mathrm{min\_tin}, u.\mathrm{max\_tin}]$ intersects $\mathcal{A}$, so Layer 2 passes.

Third, suppose Layer 3 runs (meaning `q.use_bloom = true` and `u.bloom_saturated = 0`). Because `u.bloom_saturated = 0`, no leaf in $u$'s subtree had `AMBIT_KEY_ANC_TRUNCATED`, so `leaf.anc_tins[0..n_anc-1]` records the complete ancestor chain $\mathrm{anc}(\mathrm{res}(r))$. By Definition 1, some qualifying grant $x \in \mathrm{anc}^{+}(\mathrm{res}(r))$ authorizes $r$, so $\mathrm{tin}(x) = \mathrm{leaf.anc\_tins}[j]$ for some $0 \le j < n_{\mathrm{anc}}$.

- *Case 1 ($j \ge 1$):* $x$ is a strict ancestor of $\mathrm{res}(r)$, so `ambit_internal_merge_entry` inserted $\mathrm{tin}(x)$ into $u$'s Bloom filter (and bitwise-OR propagates it up to $u$). Because $x$ is either a strict container type or untyped/self-referential, $\mathrm{tin}(x) \in S_{\mathrm{probe}}$ (or an even higher qualifying ancestor $x' \in \mathrm{anc}^{+}(x)$ is in $S_{\mathrm{probe}}$, whose `tin` is at index $j' > j \ge 1$ and is likewise in `u.bloom`).
- *Case 2 ($j = 0$ and $n_{\mathrm{anc}} = 1$):* $\mathrm{res}(r)$ is the root itself (`parent_tin = 0`). In this case `start_k = 0`, so `anc_tins[0] = tin(x)` was inserted into `u.bloom` and $\mathrm{tin}(x) \in S_{\mathrm{probe}}$.
- *Case 3 ($j = 0$ and $n_{\mathrm{anc}} > 1$):* $x = \mathrm{res}(r)$ is a non-root node with parent $y = \mathrm{parent}(x)$, so $\mathrm{tin}(y) = \mathrm{leaf.anc\_tins}[1]$ was inserted into `u.bloom`. By our probe construction (Section 3.4), whether $\mathit{perm}$ targets a strict leaf type or is untyped/self-referential, $\mathrm{tin}(y) \in S_{\mathrm{probe}}$ (unless an even higher qualifying ancestor already covers $x$, reducing to Case 1).

In every case, at least one probe $s \in S_{\mathrm{probe}}$ was added to `u.bloom`. Because a Bloom filter never produces false negatives on inserted elements [@bloom70], `BloomTest(u.bloom, s)` returns `true`, so `InternalConsistent(u, q)` returns `true`. $\square$

### 4.2 Exactness and Soundness under `FORCE RLS`

**Theorem 2 (Exactness and Soundness).** *When every row's `ambit_key` reflects the current resource tree, Algorithm 1 returns the exact authorized sorted page of Definition 2, and every returned row satisfies Definition 1 regardless of index state.*

*Proof.* Every row in `bench.products` is protected by PostgreSQL `FORCE ROW LEVEL SECURITY` evaluating `ambit_key @> ambit.auth_query(...)`, which invokes `LeafConsistent` against the exact subtracted interval set $\mathcal{A}$ computed from the same MVCC snapshot. Thus no unauthorized row can ever be returned, even if an index scan is bypassed or an internal Bloom filter produces false positives (*soundness*). For *exactness*, `Distance` on any internal node $u$ returns $\min_{r \in u} s(r)$ (ascending) or $-\max_{r \in u} s(r)$ (descending), which is an admissible lower bound on every leaf in $u$'s subtree. Standard best-first branch-and-bound on a min-heap therefore pops every matching leaf in non-decreasing order of `Distance`; Theorem 1 guarantees no authorized leaf is pruned; PostgreSQL breaks `sort_val` ties using the secondary `ORDER BY id` clause; and stopping at `LIMIT P` yields the exact first $P$ authorized rows after cursor $u_q$. $\square$

### 4.3 Multi-Axis Complexity Comparison

**Theorem 3 (Multi-Axis Cost Bounds).** *Let $B_L$ and $B_I$ denote leaf and internal GiST page capacities (about 85 and 13 entries per 8 KB page at $D=6$), $I$ the number of indexed sort orderings, and $p_{\mathrm{fp}}(u) \le 1 - (1 - (1 - e^{-h n_{\mathrm{anc}}(u)/m})^h)^{|S_{\mathrm{probe}}|}$ the Bloom false-positive probability at internal node $u$. Then:*

1. **Storage:** Each sort index stores exactly $N$ leaf tuples of size $32 + 8D$ bytes, occupying $O(N \cdot (1 + D/B_L))$ pages per index—only **1 physical tuple per row**, compared to $O(N \cdot D)$ physical rows per projection in [@projections].
2. **Reads across $(N, D, \sigma, k, P)$:** Computing `AmbitQuery` runs once in $O((G + |\mathcal{D}|) \log(G + |\mathcal{D}|))$ time. When internal Bloom filters are unsaturated at tree level $\ell$ (effective branching factor covering $L_\ell$ leaves), pruning discards unauthorized buckets in $O(1)$ per bucket, yielding $O(P \log N + P_{\mathrm{fp}})$ page visits, where $P_{\mathrm{fp}}$ is the small expected number of false-positive internal buckets before the $P$-th match. Because ancestor chains are read inline inside each leaf key rather than joined across $D$ levels, read latency is **$O(1)$ in hierarchy depth $D$** (up to the slight linear leaf-width factor). When grant fan-out $k > 256$, disabling Bloom yields streaming kNN cost $O(\min(P/\sigma, N) / B_L)$—avoiding the $O(k \cdot P)$ cliff of projections.
3. **Writes and Subtree Moves:** A single row insert writes 1 heap tuple and 1 GiST tuple per index in $O(I \log N)$ time with amortized $O(1)$ Euler gap allocation. Moving a subtree of $N_x$ rows updates `ambit_key` on the $N_x$ affected rows in $O(N_x \cdot I \log N)$—independent of depth $D$ in row count—while deactivating a subtree touches **zero** application rows ($O(1)$).

Table 2 summarizes the asymptotic trade-offs across every axis side by side.

**Table 2. Asymptotic Big-O comparison across workload axes ($N$: rows, $D$: depth, $\sigma$: selectivity, $k$: minimal scopes, $P$: page size, $I$: indexed orderings, $N_x$: rows in moved subtree, $R$: rows scanned to $P$-th hit).**

| Axis / Metric | Plain PostgreSQL RLS [@shrbac] | Ancestor Projections [@projections] | AmbitDB GiST (`pg_ambit`) |
| --- | --- | --- | --- |
| Read (uniform, selectivity $\sigma$) | $O((P/\sigma) \cdot D)$ | $O(k \cdot P \log k + P \cdot D)$ | $O(P \log N + P_{\mathrm{fp}})$, **$O(1)$ in $D$** |
| Read (far-end tail or mid-tree) | $O(N \cdot D)$ | $O(k \cdot P \log k + P \cdot D)$ | $O(P \log N + P_{\mathrm{fp}})$ |
| Read (high fan-out $k \gg 256$) | $O((P/\sigma) \cdot D)$ | $O(k \cdot P \log k)$ (degrades linearly) | $O((P/\sigma)/B_L)$ (Bloom off; dense kNN) |
| Storage per sort ordering | $O(N)$ (B-tree only) | $O(N \cdot D)$ ($D+1$ copies/row) | $O(N \cdot (1 + D/B_L))$ (1 entry/row) |
| Single row insert | $O(I \log N)$ | $O(I \cdot D \log(N D))$ | $O(I \log N)$ |
| Deactivate / reactivate subtree | $O(1)$ | $O(N_x \cdot I \cdot D \log(N D))$ | **$O(1)$** (0 application rows touched) |
| Move subtree ($N_x$ rows) | $O(1)$ (parent pointer) | $O(N_x \cdot I \cdot D \log(N D))$ | $O(N_x \cdot I \log N)$ |
| Security enforcement boundary | Mandatory in-DB RLS | Application ORM library | Mandatory in-DB `FORCE RLS` + C hooks |

---

## 5. In-Engine Architecture and Four Systems Optimizations (`pg_ambit`)

Moving hierarchical RBAC out of an ORM and directly into PostgreSQL solves two problems at once: it closes every bypass path for raw SQL clients and autonomous agents, and it exposes low-level PostgreSQL hooks (`GiST`, `sortsupport`, selectivity estimators, advisory locks, and transaction callbacks) that SQL-only extensions cannot reach. Fig. 4 shows the full architecture of `pg_ambit`.

![Figure 4. Mandatory in-engine security boundary of AmbitDB (pg_ambit). Untrusted clients connect under registered admin, direct, or delegate database roles; C-memory principal state, ProcessUtility and Executor hooks, FORCE RLS, and the subtree-aware GiST index all execute inside one PostgreSQL backend and MVCC snapshot.](figures/security-boundary.svg)

### 5.1 Mandatory Security Boundary in C

PostgreSQL applications commonly pass end-user identity to RLS policies via custom session variables (`SET LOCAL app.user_id = ...`). That pattern is fragile: any SQL injection, misconfigured connection pool, or agent-generated `SET` statement can spoof `app.user_id`, and pooled sessions can leak the previous request's identity across transaction boundaries.

AmbitDB eliminates GUC-based identity altogether. Every connecting database role is registered in `ambit.db_roles` in one of three modes: `admin` (unrestricted DBA/migration role), `direct` (pinned permanently to one principal and optional `allowed_scope`, suitable for autonomous AI agents or per-service roles), or `delegate` (a trusted backend or PostgREST pooler allowed to call `ambit.set_principal(principal_id)`). Inside `ambit_principal.c`, `ambit.set_principal()` stores the active principal strictly in **backend C static memory** (`g_delegate_principal`), invisible to `SHOW` and unmodifiable by `SET` or `set_config()`. Two PostgreSQL callbacks keep this state airtight:

- `RegisterXactCallback` unconditionally zeroes `g_delegate_principal`, per-transaction caches, and action frames on every `COMMIT`, `ABORT`, or parallel commit/abort—preventing cross-request pool bleed.
- `RegisterSubXactCallback` pushes and restores `g_delegate_principal` across `SAVEPOINT` and `ROLLBACK TO SAVEPOINT`.

Around execution, `pg_ambit.c` installs `ProcessUtility_hook`, `ExecutorStart_hook`, and `ExecutorEnd_hook`. For non-admin roles, `ProcessUtility_hook` blocks DDL attempts to alter policies, disable RLS, or touch `ambit_sys` internals. `ExecutorStart_hook` extracts PostgreSQL's `updatedCols` bitmap into a C bitmask so row triggers can enforce column-level write permissions (e.g., permitting `product.edit` while forbidding `price` changes without `product.reprice`), and clamps `statement_timeout` and `work_mem` to superuser-configured ceilings. Every protected table enables `FORCE ROW LEVEL SECURITY` with policies invoking `ambit_key @> ambit.auth_query(...)`, ensuring that `SELECT`, `INSERT`, `UPDATE`, and `DELETE` from any client share the exact same MVCC snapshot.

### 5.2 Optimization 1 (PR 2): Bottom-Up Sorted GiST Build and Custom Selectivity

Our initial multi-axis benchmark (`00_baseline`) uncovered two severe PostgreSQL planner and storage issues that did not show up on isolated 1,000,000-row single-caller tests:

1. **The small-$N$ and large-$P$ planner cliff.** PostgreSQL's built-in containment selectivity estimator (`contsel`) returns a hardcoded constant `0.001` for the `@>` operator. On our 10,000-row table, PostgreSQL estimated $10{,}000 \times 0.001 = 10$ matching rows—fewer than `LIMIT 20`! Concluding that a bitmap scan over 10 rows plus an in-memory sort would beat streaming GiST kNN, the planner chose `Bitmap Index Scan + Sort`—materializing, heap-fetching, and RLS-filtering *all 10,000 rows* for an Administrator query (139.52 ms, 29,811 buffers!). The exact same cliff struck `100k` at `P = 200` (`100,000 * 0.001 = 100 < 200`), taking 19.52 ms (5,245 buffers). Implementing a dedicated selectivity estimator (`ambit_key_matches_restrict`), which returns exact span fraction for constant `AmbitQuery` values and a conservative `0.25` for `STABLE ambit.auth_query(...)` expressions, ensures streaming GiST kNN always wins for bounded `LIMIT` queries while selective equality B-trees (such as `WHERE store_id = 5000`) still win when appropriate. That single change sped up the 10k Administrator query by **368x** (139.52 ms to 0.38 ms) and `100k P=200` by **4.3x** (19.52 ms to 4.45 ms).
2. **Sorted GiST bulk build (`FUNCTION 11: sortsupport`).** Without `sortsupport`, PostgreSQL builds a GiST index by buffered top-down insertions, leaving pages ~60% full with overlapping sibling sort ranges. Adding `ambit_gist_sortsupport` ordering leaves strictly by `(sort_val, tie_key)` enables PostgreSQL's bottom-up sorted GiST builder, cutting 1,000,000-row index size by **35.7%** (193.62 MB to 124.50 MB), eliminating sibling sort-range overlap, and speeding up $k=10{,}000$ single-product reads by **34.7x** (59.79 ms / 40,317 buffers down to 1.72 ms / 134 buffers).

### 5.3 Optimization 2 (PR 3): Fine-Grained Locking, Leaf Gap Allocation, and Set-Based Subtree Refresh

Multi-axis write and concurrency benchmarking exposed three write bottlenecks:

1. **Global state lock serialization.** Baseline resource creation took `SELECT id FROM ambit_sys.state WHERE id = 1 FOR UPDATE` and bumped a global `tree_version` row on every single product insert, serializing 8 concurrent workers inserting into 8 completely different stores to 326 rows/s at 1M rows. We replaced this with a two-tier advisory lock protocol: normal resource inserts take a shared tree lock `pg_advisory_xact_lock_shared(TREE_LOCK)` plus an exclusive per-parent lock `pg_advisory_xact_lock(PARENT_LOCK, hashtext(parent_id))`, while full-tree Euler rebuilds take `pg_advisory_xact_lock(TREE_LOCK)` exclusively. Because ordinary leaf inserts never alter existing ancestor intervals, they also skip bumping `tree_version`.
2. **Exponential Euler gap exhaustion.** Baseline interval allocation gave each new child half of its parent's remaining tail (`width = tail / 2`). On a store holding a $2^{41}$ span, inserting just 41 consecutive products halved the tail to zero (`2^41 / 2^41 = 1`), triggering repeated expensive subtree respaces under bulk or concurrent inserts! We fixed this by checking whether the inserted resource type is a strict leaf type (no child type lists it in `allowed_parents`): strict leaves allocate exact `width = 2` (providing $2^{40} > 10^{12}$ inserts per store before ever respacing!), while internal container types allocate `min(tail / 64, parent_span / 4096)`.
3. **Per-transaction C caches and set-based subtree refresh.** Adding savepoint-safe C caches for ancestor paths, parent gaps, type edges, and policy metadata, replacing SPI UUID generation with zero-SPI `pg_strong_random()`, and rewriting `ambit_refresh_sort_indexes_for_subtree()` as a single set-based recursive CTE with zero-SPI `ambit_sys.pack_key()` (and localized `SET LOCAL enable_seqscan = off` inside `ambit_sys_enter()`'s GUC nest level so PostgreSQL always uses the index on `resource_id` for localized moves) increased 8-worker concurrency at 1M rows by **5.20x** (326 to 1,697 rows/s), cut 1,000-row transactional bulk inserts by **1.82x** (2,097 to 1,150 ms), and accelerated 2,000-product region moves by **1.68x** (617.9 to 367.3 ms).

### 5.4 Optimization 3 (PR 4): Ancestor-Only Bloom and Controlled Ablation Hook

Finally, we implemented the ancestor-only Bloom encoding and exact parent-probe mapping from Section 3.4, along with a superuser-only (`PGC_SUSET`) diagnostic GUC `ambit.gist_prune_mode` accepting `full` (default), `euler_only` (disables Layer 3 Bloom pruning), and `sort_only` (disables Layers 2 and 3, keeping only sort-ordered GiST kNN). This hook enables the exact controlled ablation study reported in Section 6.4 without recompiling the extension.

---

## 6. Evaluation

### 6.1 Research Questions

We evaluate AmbitDB across five research questions spanning every Big-O axis:

- **RQ1 (1M Selectivity & Position):** How does AmbitDB compare against plain PostgreSQL RLS and Paper 2's ancestor-partitioned projections across dense, sparse, far-end tail, mid-tree far-end, deactivated-subtree, and high-fan-out callers at 1,000,000 products?
- **RQ2 (Controlled Pruning Ablation):** How much does each layer of our three-layer GiST pruning (`sort_only` vs. `euler_only` vs. `full`) contribute on tail vs. mid-tree callers?
- **RQ3 (Multi-Axis Big-O Scaling):** How do latency and buffer touches scale with table size $N \in \{10\text{k}, 100\text{k}, 1\text{M}\}$, hierarchy depth $D \in \{3, 6, 12\}$, grant fan-out $k \in [1, 10{,}000]$, and page/cursor depth $P \in \{20, 200\}$?
- **RQ4 (Progressive Optimization Impact):** What did each engineering optimization (PRs 2, 3, and 4) contribute independently?
- **RQ5 (Storage, Build, Writes, Moves, and Concurrency):** What are the index size, build time, insert latency, concurrent throughput, and subtree-move costs across all five datasets compared against plain B-trees and Paper 2 projections?

### 6.2 Setup, Datasets, and Exactness Verification

**Platform.** All AmbitDB and plain PostgreSQL RLS experiments ran on one Apple M1 Max laptop (10 CPU cores, 32 GB RAM, macOS) inside Docker running PostgreSQL 17.12 (`pg_ambit` 1.2). Because all five databases fit in shared buffers, warm-cache **8 KB buffer hits** (`shared_hit + shared_read` from `EXPLAIN (ANALYZE, BUFFERS, FORMAT JSON)`) provide an exact, hardware-independent measure of work alongside median execution latency (milliseconds across repeated runs after warm-up). All Paper 2 projection numbers are quoted verbatim from [@projections] (PostgreSQL 16 on the exact same Apple Silicon hardware class and identical 1,000,000-product retail schema).

**Datasets.** Our reproducible benchmark harness (`benchmarks/suite.py`) generates five deterministic hierarchies:

- `bench_10k_d6`: $N=10{,}000$ products, $D=6$ (100 stores, 10,133 resources).
- `bench_100k_d3`: $N=100{,}000$ products, $D=3$ (`root -> store -> product`, 1,000 stores, 101,002 resources).
- `bench_100k_d6`: $N=100{,}000$ products, $D=6$ (1,000 stores, 101,156 resources).
- `bench_100k_d12`: $N=102{,}400$ products, $D=12$ (12-level binary-branching hierarchy down to 1,024 stores, 104,447 resources).
- `bench_1m_d6`: $N=1{,}000{,}000$ products, $D=6$ (5 divisions, 50 chains, 500 regions, 10,000 stores, 1,010,556 resources—matching [@projections]), augmented with two adversarial cases: `store:5000` (a **mid-tree far-end store** whose 100 products sit at price $+1000$ while sitting in the middle of the Euler coordinate space) and a **deactivated 50% subtree** (10 of 20 stores deactivated inside `region:2`).

**Exactness Verification.** Before timing any read query, the benchmark suite asserts exact row-by-row `(id, price)` equality between AmbitDB's GiST query and an independent ground-truth SQL Euler query. All 308 extension regression tests (including C/SQL security tests, adversarial RLS bypass tests, extension upgrade `1.0 -> 1.1 -> 1.2`, and PostgREST RS256 JWKS integration tests) pass alongside 100% exact benchmark verification.

### 6.3 RQ1: One-Million-Row Comparison vs. Plain RLS and Projections

Table 3 and Fig. 5 report the 1,000,000-product first-page benchmark (`P = 20`, ordered by `(price, id)`). Under plain PostgreSQL RLS, latency tracks $R$—from 0.93 ms for an administrator to 199.59 ms for a region manager, 3,852.01 ms (927,687 buffers) for a uniform store manager, and over 20 seconds (~4.9 million buffers) for both far-end callers.

AmbitDB serves **every single primary caller in under 1 millisecond** (0.38–0.91 ms, 109–498 buffers):

- **Store manager (mid, uniform, 0.01%):** 0.614 ms (165 buffers)—**6,274x faster** than plain RLS (3,852 ms) and **36.8x faster** than Paper 2 projections (22.6 ms).
- **Far-end high-tin tail (`chain:50`, 2%):** 0.383 ms (109 buffers)—**52,636x faster** than plain RLS (20,160 ms) and **42.8x faster** than projections (16.4 ms).
- **Far-end mid-tree store (`store:5000`, 0.01%):** 0.906 ms (498 buffers)—**22,620x faster** than plain RLS (20,493 ms).
- **10,000 single-product grants ($k = 10{,}000$):** 1.723 ms (134 buffers)—**226x faster** than Paper 2 projections (390.2 ms), eliminating the high-fan-out cliff completely.
- **Scoped DB role (1 store) and Deactivated 50% subtree:** 0.501 ms (165 buffers) and 0.764 ms (167 buffers), demonstrating zero overhead for role scope ceilings and instant $O(1)$ deactivation subtraction.
- **Honest trade-off (`Scoped store SQL filter`):** When the application query already includes `WHERE store_id = 4999`, plain PostgreSQL RLS uses the `(store_id, price, id)` B-tree directly in 0.754 ms (152 buffers), whereas AmbitDB takes 1.604 ms (492 buffers) because it also checks `ambit_key` on each fetched store row (still 8x faster than Paper 2's 12.8 ms multi-statement round trip).

**Table 3. First page of 20 products sorted by price on 1,000,000 products (`bench_1m_d6`). Plain RLS and AmbitDB ran on PG17; Projections [@projections] reports published PG16 medians on the identical retail hierarchy.**

| Caller (selectivity) | Plain RLS (ms) | RLS (bufs) | Proj. [@projections] (ms) | AmbitDB (ms) | AmbitDB (bufs) | Speedup (RLS / Proj.) |
| ------------------------------- | ---: | ---: | ---: | ---: | ---: | ---: |
| Administrator (100%) | 0.925 | 156 | 14.0 | **0.724** | 149 | 1.3x / 19.3x |
| Division (~20%) | 2.215 | 501 | --- | **0.472** | 110 | 4.7x / --- |
| Region (`region:250`, 0.2%) | 199.591 | 49,786 | 18.6 | **0.547** | 137 | 365x / 34.0x |
| Store (mid, uniform, 0.01%) | 3,852.014 | 927,687 | 22.6 | **0.614** | 165 | 6,274x / 36.8x |
| Far-end mid-tree (`store:5000`) | 20,493.280 | 4,925,935 | --- | **0.906** | 498 | 22,620x / --- |
| Far-end tail (`chain:50`, 2%) | 20,159.665 | 4,907,116 | 16.4 | **0.383** | 109 | 52,636x / 42.8x |
| 100 stores ($k=100$, 1%) | 40.944 | 10,874 | 21.8 | **0.589** | 128 | 69.5x / 37.0x |
| 10,000 single products (1%) | --- | --- | 390.2 | **1.723** | 134 | --- / **226x** |
| Scoped DB role (1 store) | --- | --- | --- | **0.501** | 165 | --- / --- |
| Deactivated 50% (`region:2`) | --- | --- | --- | **0.764** | 167 | --- / --- |
| Scoped SQL (`store_id=4999`) | **0.754** | 152 | 12.8 | 1.604 | 492 | 0.47x / 8.0x |

[Chart callers1m, Figure 5: Median first-page latency (ms, log scale) on 1,000,000 products comparing Plain PostgreSQL RLS (PG17), Ancestor-Partitioned Projections (PG16), and AmbitDB GiST (PG17).]

### 6.4 RQ2: Controlled Pruning Ablation at 1,000,000 Rows

To prove that every layer of our GiST design pulls its weight—and is not accidental—Table 4 and Fig. 6 toggle `ambit.gist_prune_mode` across `sort_only`, `euler_only`, and `full` on the exact same 1,000,000-row index.

The numbers directly confirm the theory of Section 2.3:

1. **On Far-end high-tin tail (`chain:50`), Euler bounding boxes do the heavy lifting:** `sort_only` scans 12,095 GiST buffers (57.06 ms), whereas enabling Euler `[min_tin, max_tin]` (`euler_only`) immediately cuts buffers **111x** to 109 (0.43 ms) because cheap pages sit strictly below `chain:50`'s `tin`.
2. **On Far-end mid-tree store (`store:5000`), Euler bounding boxes fail completely:** `euler_only` touches 12,117 buffers (62.74 ms)—saving a mere 25 buffers over `sort_only` (12,142 buffers, 63.93 ms) because cheap pages span both sides of `store:5000`! Enabling the **ancestor-only Bloom filter** (`full`) slashes buffers **24.3x** (12,117 to 498) and latency **83.4x** (62.74 to 0.75 ms).
3. **On Store manager (mid, uniform), Bloom is equally decisive:** `euler_only` still scans 2,497 buffers (13.01 ms), whereas `full` cuts buffers **15.1x** to 165 (0.50 ms, **25.9x faster**).

Notice also that even `sort_only` beats plain RLS by 320–400x on far-end callers (63.9 ms vs. 20,431 ms), because evaluating `LeafConsistent` directly inside the GiST index avoids 980,000 random heap page fetches! Combining all three layers achieves the full **27,241x to 44,544x** ablation speedup over plain RLS.

**Table 4. Controlled pruning ablation on 1,000,000 products (`bench_1m_d6`) via `ambit.gist_prune_mode`. Values are median latency (ms) and 8 KB buffer hits.**

| Caller | Plain RLS | GiST `sort_only` | GiST `euler_only` | GiST `full` (Euler+Bloom) | Bloom gain (`euler` -> `full`) |
| --- | ---: | ---: | ---: | ---: | ---: |
| Administrator | 0.76 ms (156) | 0.53 ms (149) | 0.54 ms (149) | **0.53 ms (149)** | 1.0x |
| Region manager | 213.70 ms (49,786) | 0.90 ms (234) | 0.90 ms (234) | **0.50 ms (137)** | 1.8x (1.7x bufs) |
| Store manager (mid) | 3,843.24 ms (927,687) | 10.33 ms (2,497) | 13.01 ms (2,497) | **0.50 ms (165)** | **25.9x** (15.1x bufs) |
| Far-end mid-tree store | 20,431.11 ms (4,925,935) | 63.93 ms (12,142) | 62.74 ms (12,117) | **0.75 ms (498)** | **83.4x** (24.3x bufs) |
| Far-end high-tin tail | 20,490.09 ms (4,907,116) | 57.06 ms (12,095) | **0.43 ms (109)** | **0.46 ms (109)** | 1.0x (Euler prunes 111x) |
| 100 stores | 40.94 ms (10,874) | 0.62 ms (132) | 0.54 ms (132) | **0.59 ms (128)** | 1.0x (dense kNN) |

[Chart ablation, Figure 6: Controlled ablation of 8 KB buffer accesses (log scale) on 1,000,000 products. Euler bounds prune tail grants (12,095 to 109 buffers) but miss mid-tree stores (12,117 buffers); adding ancestor-only Bloom filters prunes mid-tree stores by 24x (to 498 buffers).]

### 6.5 RQ3: Multi-Axis Big-O Scaling ($N$, $D$, $k$, $P$)

Table 5 and Fig. 7 test every Big-O prediction of Theorem 3 independently:

- **Table size $N$ ($10\text{k} \to 100\text{k} \to 1\text{M}$, fixed $D=6$):** As $N$ grows 100x, Plain RLS grows linearly by 126x–142x (30.5 to 360.3 to 3,852 ms for a uniform store; 144.3 to 1,863.4 to 20,493.3 ms for the mid-tree far-end store). Over the exact same 100x table growth, AmbitDB stays flat under 1 ms (0.44 to 0.53 to 0.61 ms and 0.37 to 0.44 to 0.91 ms, Fig. 7(a)).
- **Hierarchy depth $D$ ($D = 3 \to 6 \to 12$, fixed $N \approx 100\text{k}$):** Quadrupling tree depth from 3 to 12 leaves read performance completely flat—0.54, 0.53, and 0.48 ms (159, 142, and 149 buffers) on the uniform store and 0.43, 0.44, and 0.45 ms (130, 109, and 114 buffers) on the far-end mid-tree store—empirically confirming **$O(1)$ read complexity in depth $D$**.
- **Grant fan-out $k$ ($k = 1$ to $k = 10{,}000$, $N = 1\text{M}$):** Fig. 7(b) contrasts Paper 2 projections against AmbitDB baseline and AmbitDB optimized. Projections rise linearly with $k$ (15.5 to 38.9 to 390.2 ms). AmbitDB optimized stays under 0.75 ms across $k = 1$–$500$ stores (112–204 buffers) and finishes $k = 10{,}000$ single-product grants in 1.72 ms (134 buffers)—because the $k > 256$ Bloom cutoff hands off cleanly to dense kNN streaming!
- **Page size and cursor depth ($P$):** On `bench_1m_d6` (`region:250`), page 1 (0.588 ms, 137 buffers) and keyset cursor page 5 (0.576 ms, 140 buffers) are identical, confirming $O(1)$ cursor continuation; scaling page size 10x from $P = 20$ to $P = 200$ scales linearly in $P$ (4.446 ms, 1,299 buffers).

**Table 5. Multi-axis scaling across table size $N$, depth $D$, grant fan-out $k$, and page/cursor $P$ (AmbitDB `pg_ambit` 1.2).**

| Axis | Point | Metric / Caller | Plain RLS | AmbitDB GiST (ms) | AmbitDB (bufs) |
| --- | --- | --- | ---: | ---: | ---: |
| Size $N$ ($D=6$) | $N=10\text{k}$ | Store (mid) / Mid-tree far | 30.5 ms / 144.3 ms | 0.438 / 0.371 | 106 / 87 |
| Size $N$ ($D=6$) | $N=100\text{k}$ | Store (mid) / Mid-tree far | 360.3 ms / 1,863.4 ms | 0.529 / 0.442 | 142 / 109 |
| Size $N$ ($D=6$) | $N=1\text{M}$ | Store (mid) / Mid-tree far | 3,852.0 ms / 20,493.3 ms | 0.614 / 0.906 | 165 / 498 |
| Depth $D$ ($N\approx 100\text{k}$) | $D=3$ | Store (mid) / Mid-tree far | --- | 0.543 / 0.427 | 159 / 130 |
| Depth $D$ ($N\approx 100\text{k}$) | $D=6$ | Store (mid) / Mid-tree far | --- | 0.529 / 0.442 | 142 / 109 |
| Depth $D$ ($N\approx 100\text{k}$) | $D=12$ | Store (mid) / Mid-tree far | --- | 0.482 / 0.451 | 149 / 114 |
| Fan-out $k$ ($N=1\text{M}$) | $k=1 / 10 / 50$ stores | First page ($P=20$) | --- | 0.617 / 0.735 / 0.742 | 165 / 204 / 132 |
| Fan-out $k$ ($N=1\text{M}$) | $k=100 / 200 / 500$ stores | First page ($P=20$) | --- | 0.589 / 0.722 / 0.621 | 128 / 123 / 112 |
| Fan-out $k$ ($N=1\text{M}$) | $k=10{,}000$ products | First page ($P=20$) | --- | **1.723** | **134** |
| Pagination ($N=1\text{M}$) | `region:250` | $P=20$ p.1 / p.5 cursor / $P=200$ | --- | 0.588 / 0.576 / 4.446 | 137 / 140 / 1,299 |

[Chart scaling, Figure 7: Multi-axis Big-O scaling on log-log axes. (a) Table size scaling from 10k to 1M rows (D=6): Plain RLS explodes linearly with N while AmbitDB stays below 1 ms. (b) Grant fan-out scaling from k=1 to k=10,000 at 1M rows: Projections degrade linearly to 390.2 ms while optimized AmbitDB stays under 2 ms.]

### 6.6 RQ4 & RQ5: Progressive Optimization Impact, Storage, and Write Concurrency

Table 6 isolates the impact of each optimization PR from Section 5 across our four committed benchmark snapshots (`00_baseline` through `03_ancestor_bloom`):

- **PR 2 (`sortsupport` + selectivity):** Eliminated the 10k Administrator cliff (**368x**, 139.52 to 0.38 ms), the 100k $P=200$ cliff (**4.3x**, 19.52 to 4.45 ms), and the 1M $k=10\text{k}$ cliff (**35.8x**, 59.79 to 1.67 ms), while shrinking the 1M GiST index by **35.7%** (193.6 to 124.5 MB) and build time from 60.69 s to 43.73 s.
- **PR 3 (locking + leaf gap + C caches + CTE refresh):** Cut 1M build time further to 23.00 s (and 20.98 s in PR 4), sped up 1M 1,000-row transactional inserts by **2.06x** (2,097 to 1,018 ms), accelerated 8-worker concurrency by **4.76x–5.20x** (326 to 1,697 rows/s), and cut 2,000-product region moves nearly in half (617.9 to 297.2–367.3 ms).
- **PR 4 (ancestor-only Bloom):** Cut 1M Store (mid) buffers by **47%** (311 to 165) and Far-end mid-tree store buffers by **51%** (1,014 to 498) and latency by **2.5x** (2.26 to 0.91 ms).

**Table 6. Progressive impact of each optimization stage across committed benchmark snapshots.**

| Metric | `00_baseline` (PR 1) | `01_sortsupport` (PR 2) | `02_writes_conc` (PR 3) | `03_ancestor_bloom` (PR 4) | Cumulative Gain |
| --- | ---: | ---: | ---: | ---: | ---: |
| `10k` Admin (ms / bufs) | 139.52 / 29,811 | **0.38 / 87** | 0.42 / 87 | **0.38 / 87** | **368x faster** |
| `100k D=6` $P=200$ (ms / bufs) | 19.52 / 5,245 | **4.45 / 1,218** | 4.51 / 1,218 | **4.49 / 1,218** | **4.34x faster** |
| `1M` `k=10k` prods (ms / bufs) | 59.79 / 40,317 | **1.67 / 134** | 1.64 / 134 | **1.72 / 134** | **34.7x faster** |
| `1M` Store mid (ms / bufs) | 1.22 / 303 | 0.69 / 312 | 0.94 / 311 | **0.61 / 165** | **1.99x** (-46% bufs) |
| `1M` Mid-tree far (ms / bufs) | 2.11 / 965 | 2.18 / 1,014 | 2.26 / 1,014 | **0.91 / 498** | **2.33x** (-48% bufs) |
| `1M` GiST build / size | 60.69 s / 193.6 MB | 43.73 s / **124.5 MB** | 23.00 s / 124.5 MB | **20.98 s / 124.5 MB** | **2.89x** / **-35.7%** |
| `1M` 1k-row tx bulk (ms) | 2,096.5 | 1,852.2 | **1,018.1** | 1,149.5 | **1.82x faster** |
| `1M` 8-worker conc (rows/s) | 326.4 | 343.4 | 1,552.6 | **1,696.6** | **5.20x higher** |
| `1M` Region move 2k rows (ms) | 617.9 | 680.6 | **297.2** | 367.3 | **1.68x faster** |

Finally, Table 7 summarizes storage and write costs across all five datasets. At 1,000,000 products ($D=6$), AmbitDB's single `(price, id)` GiST index occupies **124.50 MB** (only 2.07x a plain `(price, id)` B-tree of 60.17 MB, and **5.67x smaller** than Paper 2's 706 MB `(Price, Id)` projection) and builds in **20.98 s** (**2.62x faster** than Paper 2's 55 s). Even at depth $D=12$ (`100k`), storage grows gently from 9.98 MB ($D=3$) to 17.82 MB ($D=12$)—less than a 1.8x increase for a 4x deeper tree, compared to a 4x linear explosion under projections. Moving a 2,000-product region takes **367.3 ms** (faster than Paper 2's 501.0 ms for three projections), single-product inserts take **3.41 ms** (vs. 5.7 ms in Paper 2), and 8 concurrent workers sustain **1,436–1,850 rows/s** across all five datasets.

**Table 7. Storage, index build time, write latency, concurrency, and subtree-move performance across all five datasets (`03_ancestor_bloom`). Paper 2's 1M `(Price, Id)` projection occupied 706 MB, built in 55 s, inserted 1 row in 5.7 ms, and moved 2,000 products in 501.0 ms [@projections].**

| Dataset | $N$ | $D$ | B-tree (MB) | GiST (MB) | Build (s) | 1-Row Ins (ms) | 1k-Tx Bulk (ms) | 8-Worker Conc (rows/s) | Subtree Move (ms / rows) |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| `bench_10k_d6` | 10,000 | 6 | 0.62 | 1.27 | 0.14 | 5.78 | 1,791.0 | 1,435.8 | 40.1 (500) |
| `bench_100k_d3` | 100,000 | 3 | 6.03 | 9.98 | 1.76 | 4.15 | 1,151.8 | 1,849.7 | 43.8 (100) |
| `bench_100k_d6` | 100,000 | 6 | 6.03 | 12.48 | 1.81 | 3.39 | 1,217.1 | 1,645.0 | 128.9 (1,000) |
| `bench_100k_d12` | 102,400 | 12 | 6.17 | 17.82 | 2.73 | 5.59 | 1,290.6 | 1,755.5 | 184.3 (1,600) |
| `bench_1m_d6` | 1,000,000 | 6 | 60.17 | **124.50** | **20.98** | **3.41** | 1,149.5 | **1,696.6** | **367.3** (2,000) |

### 6.7 Threats to Validity

All experiments ran on a single Apple Silicon laptop under Docker with warm buffer caches. Latency figures therefore reflect in-memory CPU and buffer-pin costs rather than NVMe random-I/O latency; however, our primary conclusions also rest on exact 8 KB buffer counts, which predict cold-I/O advantage even more strongly (498 buffers vs. 4.9 million buffers). Our comparison against Paper 2 [@projections] cites published PostgreSQL 16 numbers on the identical 1,000,000-product retail hierarchy rather than re-executing SqlOS on PostgreSQL 17; small version differences cannot explain 15x–226x latency gaps or 5.67x index-size gaps. Our synthetic workloads use uniform prices and balanced fan-out; highly skewed multi-tenant distributions (e.g., one mega-store holding 50% of all rows) make uniform pages *less* diverse in distinct ancestors, reducing Bloom key load and helping AmbitDB further, whereas inserting concurrently into a single hot parent store serializes on that parent's advisory lock.

---

## 7. Related Work

### 7.1 Database-Native Hierarchical RBAC

This work is the third step in a progression toward practical database-native authorization. Classic RBAC [@sandhu96], [@ferraiolo01] and scoped extensions such as Azure RBAC [@azure-overview], ROBAC [@robac], and resource-hierarchy RBAC [@rrbac] define the semantic model. Paper 1 (SHRBAC [@shrbac]) brought enforcement into the relational database via inline ancestor walks, proving soundness and fast point checks. Paper 2 [@projections] solved sparse sorted pagination with ancestor-partitioned index projections in SqlOS [@sqlos], cutting 1M-row sparse reads from tens of seconds to ~20 ms, at the cost of $O(D)$ storage/write amplification, $O(k \cdot P)$ high-fan-out degradation, and ORM-level enforcement. AmbitDB eliminates all three drawbacks inside PostgreSQL itself using a single GiST index per sort ordering and mandatory C-level `FORCE RLS`.

### 7.2 Multi-Tenant Filtered Search Indexing

The closest algorithmic cousin to AmbitDB's internal Bloom summaries in the database literature is **Curator** [@curator], an in-memory multi-tenant vector index that embeds per-tenant Bloom filters inside the internal nodes of a shared clustering tree so filtered approximate nearest-neighbor search can skip subtrees lacking a caller's tenant. AmbitDB shares the core intuition of attaching membership summaries to internal search-tree nodes, but solves a substantially different relational systems problem: (i) instead of flat single-tenant labels, AmbitDB indexes *multi-level hierarchies* where naive full-ancestry insertion saturates upper internal filters, motivating our ancestor-only Bloom filter and exact parent-probe mapping; (ii) instead of approximate vector recall, AmbitDB delivers *exact* sorted keyset pagination with interval subtraction for deactivated subtrees and role scope ceilings; and (iii) instead of a standalone in-memory index, AmbitDB runs as a crash-safe, WAL-logged, MVCC PostgreSQL GiST access method integrated directly with `FORCE RLS`.

### 7.3 Authorization Services, Policy Compilers, and RLS

External Zanzibar-style services [@zanzibar], OpenFGA [@openfga-config], [@openfga-disc], and SpiceDB [@authzed-list] excel at point checks (`Check`) across arbitrary relationship graphs, but struggle with sorted pagination because expanding graphs backwards returns unordered sets subject to result caps and deadlines. To support native SQL sorting and pagination, AuthZed Materialize [@authzed-materialize] and Auth0 FGA [@auth0-search] stream precomputed permission facts asynchronously into the application's database—introducing eventual consistency and $O(\text{users} \times \text{objects})$ permission-table churn on grant changes. By indexing *hierarchy structure* rather than *user-object permission pairs*, AmbitDB leaves grant and deactivation changes at $O(1)$ inside the same ACID transaction.

Policy compilers such as Oso [@oso], Cerbos [@cerbos], and Open Policy Agent [@opa], along with PostgreSQL Row-Level Security [@stonebraker], [@pg-rls], [@supabase], translate policies into SQL `WHERE` predicates. As Section 2.3 and Section 6.3 show, SQL filter predicates alone cannot escape the two-dimension trap without an index that understands both sort order and subtree membership simultaneously.

### 7.4 GiST, kNN-GiST, and Tree Encodings

Hellerstein, Naughton, and Pfeffer introduced GiST [@hellerstein95] as a general template for balanced search trees; PostgreSQL extended GiST with kNN priority-queue distance ordering (`<->`) and bottom-up `sortsupport` bulk construction [@pg-gist]. Euler tour / nested-set encodings [@dietz82], [@tropashko] and closure tables [@karwin] make subtrees contiguous along the *hierarchy* axis, but not along application *sort* axes. AmbitDB bridges these two traditions by placing Euler intervals and ancestor-only Bloom summaries inside a sort-partitioned kNN-GiST tree.

---

## 8. Limitations and Future Work

Several engineering boundaries define clear avenues for future work:

- **Sort key representation.** Each `ambit_key` currently encodes a single IEEE-754 `float8` sort value plus a 64-bit tie-breaker (`id`). Numeric prices, timestamps, and scores map directly without precision loss; lexicographic text columns or multi-column composite sort keys require either an order-preserving 64-bit prefix encoding or an extended variable-length sort-key payload inside `AmbitKeyLeaf` and `AmbitKeyInternal`.
- **Deep hierarchies and Bloom saturation.** Ancestor chains deeper than `AMBIT_MAX_ANCESTORS = 16` fall back gracefully to Euler-only pruning (`bloom_saturated = 1`), preserving 0% false negatives at higher mid-tree scan cost. At 10M+ rows with very high distinct-container fan-out inside a single price slice, adaptive filter sizing (e.g., 8,192-bit internal filters or split-on-bloom heuristics) could keep Level-2 and Level-3 nodes unsaturated even further.
- **Highly selective application predicates.** When a query combines a sparse hierarchical grant with a rare orthogonal SQL filter (`WHERE category = 'clearance' AND ...`), GiST kNN skips unauthorized subtrees quickly but still examines authorized rows that fail `category = 'clearance'`. Combining equality columns into composite `ambit_key` indexes or cost-based planner switching between equality B-trees and GiST kNN is natural future work.
- **Massive subtree moves and single-parent insert hotspots.** Moving a 2,000-product region completes in 367 ms, and moving a 200,000-product division scales linearly as $O(N_x \log N)$, which should be scheduled as an online batch operation. Likewise, our per-parent advisory lock removes contention across distinct stores (1,697 rows/s across 8 stores) while still serializing concurrent inserts targeting the exact same parent store.

---

## 9. Conclusion

Hierarchical RBAC inside a relational database creates a two-dimension collision between tree membership and sort order. Plain Row-Level Security scans up to $N$ rows in sort order before filling a page, while ancestor-partitioned index projections duplicate every row $D+1$ times per index and degrade linearly with grant fan-out $k$. AmbitDB resolves both problems inside PostgreSQL with a single subtree-aware GiST index per sort ordering and mandatory in-engine `FORCE RLS`. By combining exact Euler interval algebra $(\mathrm{Grants} \cap \mathrm{Scope}) \setminus \mathrm{Deactivated}$, sort-partitioned bottom-up GiST kNN search, and 4,096-bit ancestor-only Bloom filters with exact parent-probe mapping, AmbitDB delivers sub-millisecond sorted pages on 1,000,000 products across every selectivity, position, depth, and grant fan-out—up to 52,636x faster than plain RLS and up to 226x faster and 5.67x smaller than ancestor-partitioned projections—while enforcing tamper-proof C-memory principal isolation inside a single ACID MVCC boundary.

---

## AI Disclosure

In accordance with IEEE policy, the author discloses that AI coding and writing assistants (Google Antigravity / Gemini and Anthropic Claude) were used to assist with implementation, benchmarking automation, figure generation, and manuscript editing. All architectural designs, optimization hypotheses, experimental verification criteria, and technical claims were directed and validated by the author.

---

## References

[@azure-overview] Microsoft, "What is Azure role-based access control (Azure RBAC)?," Microsoft Learn. https://learn.microsoft.com/en-us/azure/role-based-access-control/overview (accessed Dec. 2026).

[@azure-scope] Microsoft, "Understand scope for Azure RBAC," Microsoft Learn. https://learn.microsoft.com/en-us/azure/role-based-access-control/scope-overview (accessed Dec. 2026).

[@zanzibar] R. Pang, R. Caceres, M. Burrows, Z. Chen, P. Dave, N. Germer, A. Golynski, K. Graney, N. Kang, L. Kissner, J. L. Korn, A. Parmar, C. D. Richards, and M. Wang, "Zanzibar: Google's Consistent, Global Authorization System," in *Proc. USENIX ATC*, pp. 33–46, 2019.

[@openfga-parent] OpenFGA, "Parent-Child Objects," OpenFGA Documentation. https://openfga.dev/docs/modeling/parent-child (accessed Dec. 2026).

[@authzed-list] AuthZed, "Protecting a list endpoint," SpiceDB Documentation. https://authzed.com/docs/spicedb/modeling/protecting-a-list-endpoint (accessed Dec. 2026).

[@shrbac] R. Slaney, "Database-Native Authorization for Human and Autonomous Principals: The SHRBAC Model," in *Proc. IEEE COMPSAC*, 2026.

[@projections] R. Slaney, "Sorted Pagination of Authorized Rows in Hierarchical Role-Based Access Control," Technical Report / Preprint (SqlOS 11.0.0), Oct. 2026. https://github.com/ross-slaney/sqlos

[@sqlos] R. Slaney, "SqlOS," open-source library (MIT license), version 11.0.0, Oct. 2026. https://github.com/ross-slaney/sqlos

[@hellerstein95] J. M. Hellerstein, J. F. Naughton, and A. Pfeffer, "Generalized Search Trees for Database Systems," in *Proc. 21st Int. Conf. Very Large Data Bases (VLDB)*, pp. 562–573, 1995.

[@dietz82] P. F. Dietz, "Maintaining Order in a Linked List," in *Proc. 14th Annu. ACM Symp. Theory of Computing (STOC)*, pp. 122–127, 1982.

[@tropashko] V. Tropashko, "Nested Intervals Tree Encoding in SQL," *arXiv:cs/0402051*, 2004.

[@bloom70] B. H. Bloom, "Space/Time Trade-offs in Hash Coding with Allowable Errors," *Commun. ACM*, vol. 13, no. 7, pp. 422–426, 1970.

[@sandhu96] R. Sandhu, E. J. Coyne, H. L. Feinstein, and C. E. Youman, "Role-Based Access Control Models," *IEEE Computer*, vol. 29, no. 2, pp. 38–47, 1996.

[@ferraiolo01] D. F. Ferraiolo, R. Sandhu, S. Gavrila, D. R. Kuhn, and R. Chandramouli, "Proposed NIST Standard for Role-Based Access Control," *ACM Trans. Information and System Security*, vol. 4, no. 3, pp. 224–274, 2001.

[@robac] Z. Zhang, X. Zhang, and R. Sandhu, "ROBAC: Scalable Role and Organization Based Access Control Models," in *Proc. CollaborateCom*, 2006.

[@rrbac] N. Solanki et al., "Resource and Role Hierarchy Based Access Control for Resourceful Systems," in *Proc. IEEE COMPSAC*, pp. 396–401, 2018.

[@curator] Y. Jin, Y. Wu, W. Hu, B. M. Maggs, X. Zhang, and D. Zhuo, "Curator: Efficient Indexing for Multi-Tenant Vector Databases," *arXiv:2401.07119*, 2024.

[@openfga-config] OpenFGA, "Configuration," OpenFGA Documentation (listObjectsDeadline, listObjectsMaxResults). https://openfga.dev/docs/getting-started/setup-openfga/configuration (accessed Dec. 2026).

[@openfga-disc] OpenFGA maintainers, reply on ListObjects pagination, OpenFGA GitHub discussion 105, Jan. 2023. https://github.com/orgs/openfga/discussions/105

[@authzed-materialize] AuthZed, "AuthZed Materialize," AuthZed Documentation. https://authzed.com/docs/authzed/concepts/authzed-materialize (accessed Dec. 2026).

[@auth0-search] Auth0, "Search with permissions," Auth0 FGA Documentation. https://docs.fga.dev/integration/advanced/search-with-permissions (accessed Dec. 2026).

[@oso] Oso, "Local Authorization," Oso Documentation. https://www.osohq.com/docs/develop/facts/local-authorization (accessed Dec. 2026).

[@cerbos] Cerbos, "Filtering resources by permission," Cerbos Documentation. https://docs.cerbos.dev/cerbos/latest/recipes/filtering-resources (accessed Dec. 2026).

[@opa] Open Policy Agent, "Data Filtering," OPA Documentation. https://www.openpolicyagent.org/docs/filtering/ (accessed Dec. 2026).

[@stonebraker] M. Stonebraker and E. Wong, "Access Control in a Relational Data Base Management System by Query Modification," in *Proc. ACM Annual Conf.*, pp. 180–187, 1974.

[@pg-rls] PostgreSQL Global Development Group, "Row Security Policies," PostgreSQL 17 Documentation. https://www.postgresql.org/docs/17/ddl-rowsecurity.html

[@supabase] Supabase, "Row Level Security performance," Supabase Documentation. https://supabase.com/docs/guides/database/postgres/row-level-security-performance (accessed Dec. 2026).

[@pg-gist] PostgreSQL Global Development Group, "GiST Indexes," PostgreSQL 17 Documentation. https://www.postgresql.org/docs/17/gist.html

[@karwin] B. Karwin, "Moving Subtrees in Closure Table Hierarchies," Percona Blog, Feb. 2011. https://www.percona.com/blog/moving-subtrees-in-closure-table/
