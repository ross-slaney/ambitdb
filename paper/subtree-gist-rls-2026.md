# Subtree-Aware GiST Indexing for Scoped Access Control in PostgreSQL

Ross Slaney

**Abstract.** Many business applications organize data in a hierarchy—products in stores, stores in regions, regions in chains—and assign roles to users at nodes of that hierarchy so that a role's permissions apply there and at every active node beneath it. PostgreSQL Row-Level Security (RLS) enforces these rules inside the database, but sorted pagination is slow: returning 20 products sorted by price from a 1,000,000-row table walks the price index and discards unauthorized rows until 20 pass, taking 1.28 seconds for one store and up to 6.80 seconds when a caller's products sit at the high-price end. Copying every row under each ancestor in separate sorted shadow tables avoids scanning, but multiplies storage and write work by tree depth. We present a single-copy PostgreSQL Generalized Search Tree (GiST) index and planner hook that automatically mirrors ordinary SQL B-tree indexes into 64-byte composite sort keys paired with Euler interval bounds and 4,096-bit ancestor-only Bloom filters. Developers write standard, unmodified SQL (`CREATE INDEX` and `ORDER BY ... LIMIT P`)—either statelessly from an application pool or under mandatory `FORCE ROW LEVEL SECURITY`—while a custom scan node (`AmbitSubtreeIndexScan`) traverses the GiST index in best-first order, skipping unauthorized subtrees in constant time and breaking 64-byte prefix ties via PostgreSQL `SortSupport`. On 1,000,000 products, sorted pages complete in 0.49–1.21 ms under `FORCE RLS` (and 0.79–2.20 ms in stateless mode), up to 12,200x faster than plain RLS, while using 4.8x less index space and building 13.6x faster than ancestor projections.

---

## 1. Introduction

Access control in a business application decides, for every request, which rows a caller may see or modify. In many applications, the data forms a hierarchy. A retailer organizes products into stores, stores into regions, regions into chains, and chains into divisions. Authority attaches to nodes of that tree: a regional manager may view and reprice every product in a region's stores, a store manager holds the same authority over a single store, and an auditor may view products across a set of stores without modifying them.

Scoped role-based access control expresses this authority with three elements. A *permission* names an operation on data, such as *view products* or *change prices*. A *role* is a named set of permissions: a *Manager* role might carry both permissions, whereas a *Viewer* role carries only *view products*. A *grant* assigns a role to a principal—a user, group, service account, or autonomous agent—at one node of the resource tree, called its *scope*, and the role's permissions apply at that node and at every active node beneath it. Classic role-based access control (RBAC) [@sandhu96], [@ferraiolo01] defined hierarchies of *roles* over flat objects; scoped access control instead organizes the *resources* into a hierarchy, the same pattern used in Azure RBAC [@azure-overview], [@azure-scope] and in relationship-based authorization services such as Google Zanzibar [@zanzibar], OpenFGA [@openfga-parent], and SpiceDB [@authzed-list].

In PostgreSQL, access control inside the database is commonly enforced through **Row-Level Security (RLS)** [@pg-rls] when untrusted clients connect directly, or through an explicit authorization predicate when a stateless backend application queries through a shared connection pool. Checking a single row fetched by primary key is fast in both settings.

[Chart rlshero, Figure 1: First-page latency for 20 products sorted by price under standard PostgreSQL Row-Level Security (RLS) versus our subtree-aware composite GiST scan on unmodified SQL. (a) Five callers on 1,000,000 products (log scale). (b) Scaling from 10,000 to 1,000,000 products at tree depth 6 (log-log scale). Plain RLS grows linearly with table size to 6.80 seconds; our index stays at 0.54--1.21 ms.]

Listing authorized rows in sorted pages, however, is slow. Suppose a store manager opens a product catalog showing 20 products per page, sorted by price. The store owns 100 products, while the table holds 1,000,000 products across 10,000 stores. Because the B-tree index on price interleaves all 10,000 stores together, PostgreSQL walks the price index from lowest price upward and evaluates the authorization check on each row until 20 pass. Every product belonging to another store that happens to be cheaper than the store's 20th cheapest product is read and discarded.

Fig. 1 shows the resulting gap on PostgreSQL 17. An administrator who may view every row gets a page of 20 products in about a millisecond (1.08 ms). A store manager whose 100 products are spread evenly through the price range must inspect and discard 185,215 unauthorized rows, taking **1.28 seconds** (1,283.7 ms). If a store's or chain's products happen to carry the highest prices in the catalog, plain RLS inspects and discards roughly **980,000 rows** and takes **6.68 to 6.80 seconds** for the first page (and over **2.05 seconds** even when rewritten as an inline SQL interval-join policy). As Fig. 1(b) illustrates, plain RLS latency grows linearly with table size $N$, turning interactive pagination into multi-second stalls as tables grow.

A natural first question is why an engineer cannot solve this with a standard composite B-tree index on `(store_id, price)`, or by collecting the caller's rows first and sorting them afterwards. A composite index on `(store_id, price)` helps only when authority attaches to a single store; it cannot serve a regional manager spanning 20 stores, a chain manager spanning 200 stores, or a tree of arbitrary depth without issuing and merging separate range scans for every store beneath the granted node. Collecting all authorized rows first and sorting them afterwards avoids reading unauthorized rows, yet for a chain manager with 20,000 products or a division manager with 200,000 products it reads and sorts every authorized row just to show the cheapest 20—taking nearly a full second even when indexed solely along tree coordinates. Copying every row once under each of its ancestors in sorted shadow tables—the *ancestor-partitioned projections* of [@projections]—makes single-scope pages fast (~16–23 ms at 1,000,000 rows), but multiplies storage and write work by tree depth $D$ (706 MB for one price projection at depth 6) and degrades linearly when a caller holds many separate grants.

This paper presents a single-copy PostgreSQL index and planner extension that resolves these trade-offs transparently for **standard, unmodified SQL**. Developers declare ordinary B-tree indexes (`CREATE INDEX ON products (price, id)`) and issue ordinary `ORDER BY price ASC, id ASC LIMIT 20` queries—without non-standard query operators or manual index key columns. Behind the scenes, our extension mirrors each B-tree index into a **Generalized Search Tree (GiST)** index [@hellerstein95] whose leaves store an order-preserving 64-byte composite sort key alongside the row's tree coordinates, and whose internal pages summarize their subtrees with an *Euler interval bound* and a 4,096-bit **ancestor-only Bloom filter**. A planner hook (`set_rel_pathlist_hook`) recognizes sorted authorized queries—both stateless `WHERE ambit.visible(...)` queries and mandatory `FORCE ROW LEVEL SECURITY` queries—and executes a custom best-first scan (`AmbitSubtreeIndexScan`) that skips unauthorized subtrees in constant time while breaking any 64-byte prefix ties exactly through PostgreSQL `SortSupport`.

Making this design work across all workloads rests on three key ideas. First, an internal page's minimum and maximum tree coordinates prune grants near the edges of the hierarchy, but fail completely for a store sitting in the middle of the tree because every cheap page mixes low-coordinate and high-coordinate stores; adding an internal Bloom filter solves this case. Second, inserting every product's own unique identifier into internal Bloom filters saturates upper tree levels past 85% bit density, disabling pruning; omitting each leaf's own identifier—hashing *ancestors only*—keeps upper filters unsaturated while mapping direct leaf grants to parent probes preserves zero false negatives. Third, intercepting standard SQL `ORDER BY` pathkeys, leading equality filters, and keyset cursors in a C planner hook eliminates custom GiST query syntax (`@>` / `<->`) altogether while supporting multi-column composite sort keys across numbers, timestamps, UUIDs, and collated strings.

This paper makes four contributions:

- **An analysis of sorted pagination under hierarchical access control**, explaining why scanning in sort order, composite B-trees on one container column, 1D tree-coordinate indexes, ancestor projections, and interval bounding boxes alone each hit scaling walls (Sections 2 and 3).
- **Composite subtree-aware GiST indexing with ancestor-only Bloom filters and transparent custom scan execution**, combining sparse 64-bit Euler interval algebra, automatic B-tree index mirroring into 64-byte composite `ambit_ckey_ops` keys, exact parent-probe derivation, and `SortSupport` tie-breaking over plain SQL (Section 4).
- **Proofs of zero false negatives, exact sort order, soundness, and multi-axis complexity bounds** across table size $N$, depth $D$, selectivity $\sigma$, grant count $k$, and page size $P$ (Section 5), together with a PostgreSQL 17 implementation supporting both stateless backend pools and connection-scoped `FORCE ROW LEVEL SECURITY` (Section 6).
- **An empirical evaluation across five datasets** up to 1,000,000 rows and depth 12 comparing plain-SQL execution against native PostgreSQL RLS and ancestor projections across selectivity, tree position, controlled pruning ablation, grant fan-out, deep keyset cursors, storage, and concurrent writes (Section 7).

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

1. **Groups.** Principals may belong to groups (including nested parent groups), and any grant assigned to an active group applies to all of its active members.
2. **Validity windows and principal expiration.** Grants carry optional `valid_from` and `valid_until` timestamps, and service or agent principals carry an optional `expires_at` timestamp enforced by the database clock.
3. **Resource deactivation.** A resource may be marked inactive—for example, when store `S2` closes. An inactive node halts downward inheritance, so Maria's grant at `R1` no longer reaches `p3` and `p4` in `S2`.
4. **Connection scope ceilings.** A database login (such as a per-principal connection string minted for an external analyst or AI agent) may be pinned to a maximum scope node, capping every query on that connection to the intersection of the principal's grants and that ceiling.

### 2.2 Formal Access Decision and Authorized Pages

Resources form a rooted tree of maximum depth $D$. For any resource $r$, let $\mathrm{anc}(r) = (r, \mathrm{parent}(r), \ldots, \mathrm{root})$ be its ancestor chain, and let $\mathrm{anc}^{+}(r)$ be the longest prefix of $\mathrm{anc}(r)$ whose nodes are all active (empty if $r$ itself is inactive). For an active, non-expired principal $p$, $\mathrm{resolve}(p)$ contains $p$ and all active, non-expired groups reachable from $p$. A grant $(p', \mathit{role}, x, t_1, t_2)$ is active at time $t$ if $t \in [t_1, t_2]$.

**Definition 1 (Scoped Access Decision).** *For principal $p$, connection scope ceiling $x_{\mathrm{scope}}$ (defaulting to $\mathrm{root}$), permission $\mathit{perm}$, resource $r$, and time $t$, $\mathrm{allowed}(p, x_{\mathrm{scope}}, \mathit{perm}, r, t)$ holds if and only if: (i) $x_{\mathrm{scope}} \in \mathrm{anc}^{+}(r)$; (ii) there exist $p' \in \mathrm{resolve}(p)$, $x \in \mathrm{anc}^{+}(r)$, and an active grant $(p', \mathit{role}, x, t_1, t_2)$ with $\mathit{perm} \in \mathrm{perms}(\mathit{role})$; and (iii) if $\mathit{perm}$ is restricted to one resource type, $r$ has that type.*

Let $T$ be an application table of $N$ rows in which each row $r \in T$ belongs to resource $\mathrm{res}(r)$ and carries a composite sort tuple $K(r) = (c_1(r), c_2(r), \ldots, c_m(r), \kappa(r))$ ending in unique primary key $\kappa(r)$ so that $K$ defines a strict total order on $T$.

**Definition 2 (Authorized Sorted Page).** *Given table $T$, optional leading equality prefix $\psi$, direction vector $d \in \{\mathrm{ASC}, \mathrm{DESC}\}^{m+1}$, keyset cursor $u$ (empty for page 1, or the last tuple key of the previous page), page size $P$, and caller $(p, x_{\mathrm{scope}}, \mathit{perm}, t)$, the authorized page is the sequence of the first $P$ rows $r \in T$ ordered by $(K, d)$ such that $K(r)$ strictly follows $u$, $\psi(r)$ holds, and $\mathrm{allowed}(p, x_{\mathrm{scope}}, \mathit{perm}, \mathrm{res}(r), t)$ holds.*

In the running example (all stores active), Lee's first page of $P = 2$ products sorted by price is `p1` (price 3) and `p3` (price 5). Products `p5` (price 1) and `p6` (price 2) are cheaper, but they lie in `S3`, where Lee holds no grant.

Throughout the paper, $N$ is the number of rows in $T$, $D$ is hierarchy depth, $V$ is the caller's number of authorized rows, $\sigma = V / N$ is the caller's selectivity, $G$ is the caller's number of qualifying grants, $k$ is the number of minimal granted scopes (after dropping grants covered by a higher grant), and $P$ is the page size.

### 2.3 Four Existing Approaches and Why Each Hits a Wall

An authorized sorted page combines two independent dimensions: *tree membership* (which rows the caller may see) and *sort order* (which rows come first). Because standard B-tree indexes order rows along one dimension at a time, existing methods each hit a distinct scaling wall:

1. **Checking rows in sort order (Plain RLS).** PostgreSQL walks the `(price, id)` B-tree and evaluates the access check on each row until $P$ rows pass. If the caller's authorized fraction $\sigma$ is spread evenly across prices, PostgreSQL examines about $P / \sigma$ rows—nearly 200,000 rows for a single store owning 0.01% of a 1,000,000-row table. If the caller's $V$ rows sit at the expensive end of the catalog, PostgreSQL examines $N - V + P$ rows before filling the first page (Fig. 3(a)). Faster per-row access checks reduce constant factors (e.g., from 6.80 s down to 0.96–2.06 s), but still scan ~980,000 unauthorized rows.
2. **Indexing one container column (`(store_id, price)`).** Adding a composite B-tree on `(store_id, price)` makes a single store fast, provided the query explicitly filters on `store_id`. It breaks as soon as authority attaches higher in the hierarchy: a regional manager covers 20 stores, a chain manager covers 200 stores, and a division manager covers 2,000 stores. In a general tree of depth $D$, no single container column matches every level at which grants may be assigned.
3. **1D tree-coordinate indexing (`_ambit_tin` first, then sort).** Indexing rows along a 1D hierarchy interval coordinate quickly collects a tiny 100-row leaf store and sorts those 100 rows in memory, yet breaks down for mid-density callers: for a 20,000-row chain manager (`Chain 50` at the high-price end), PostgreSQL either fetches and sorts all 20,000 heap rows ($\Theta(V)$ work) or misestimates cost and falls back to scanning 980,000 rows of the price B-tree (~964 ms).
4. **Ancestor-partitioned index projections [@projections].** Copying every row once under each of its active ancestors in sort order lets any single-scope caller read $P$ consecutive entries from one range. However, storing $D + 1$ copies per row for every indexed sort column multiplies index storage and write amplification by $O(D)$ (706 MB per sort ordering on 1,000,000 products at depth 6), requires rewriting every descendant entry when a resource is deactivated or moved, and requires $k$ separate range reads and a $k$-way merge ($O(k \cdot P \log k)$) for callers holding $k$ separate grants.

To avoid all four walls at once, we want a **single-copy index** automatically synchronized with standard SQL `CREATE INDEX` declarations that walks in exact composite sort order while skipping unauthorized slices of the sort order in constant time.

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

1. **Union of active grants:** Expand $\mathrm{resolve}(p)$ in C across active group memberships and take the union of $[\mathrm{tin}(x), \mathrm{tout}(x)]$ across all active grants whose role carries $\mathit{perm}$, coalescing overlapping or nested intervals (so Lee's grant on `S2` merges automatically into Lee's grant on `R1`).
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
- **Middle-of-tree store (cannot be pruned):** Now suppose a single store sitting near the middle of the tree (`Store 5,000` out of `10,000`, `tin` near 50%) carries premium prices while other stores have uniform prices. Because every cheap page mixes dozens of products drawn across stores `1..4,999` and `5,001..9,800`, its `min_tin` sits near Store 1 and its `max_tin` sits near Store 9,800. Its bounding box `[min_tin, max_tin]` therefore spans almost the entire tree and **overlaps Store 5,000 on every single cheap page**.

As Section 7.3 confirms empirically, an Euler-bounding-box-only index reads 18,534 index buffers (58.86 ms) for that mid-tree store—saving only 30 buffers compared to having no authorization pruning at all (18,564 buffers, 57.80 ms). Skipping those cheap pages requires answering a *set-membership* question on each internal page: **"Does any row in this sort bucket descend from Store 5,000?"** Section 4 answers that question inside a composite PostgreSQL GiST index.

![Figure 3. Two bottlenecks in hierarchical sorted pagination on 1,000,000 products. (a) Plain RLS walks the price B-tree and discards 983,577 rows (6.80 s) before reaching a high-priced store. (b) In a price-ordered tree, cheap pages mix low-tin and high-tin stores, so their [min_tin, max_tin] range swallows a middle-of-tree store on every cheap page; an ancestor Bloom filter skips them in O(1).](figures/bounding-box-trap.svg)

---

## 4. Composite Subtree-Aware GiST Indexing and Transparent Custom Scan

We now combine multi-column composite sort ordering, Euler interval bounds, and ancestor-only Bloom filters inside a single-copy PostgreSQL GiST index driven transparently from standard SQL.

### 4.1 GiST, Bloom Filters, and Automatic B-Tree Mirroring

PostgreSQL's **Generalized Search Tree (GiST)** [@hellerstein95] separates physical tree management—8 KB disk pages, shared buffer caching, write-ahead logging (WAL), crash recovery, MVCC visibility, and concurrent page splits—from key layout callbacks (`union`, `penalty`, `picksplit`, `consistent`, and `sortsupport`). To summarize subtree membership compactly inside `union`, we use a **Bloom filter** [@bloom70]: a fixed-size array of $m$ bits with $h$ hash functions that guarantees *zero false negatives* and combines child filters in `union` via a single bitwise OR.

Instead of asking developers to declare custom GiST indexes or rewrite SQL queries with custom GiST operators, registering a table (via `ambit.index_table` for stateless backends or `ambit.protect_table` for RLS-enforced tables) automatically mirrors every normal multi-column B-tree index (`CREATE INDEX ON products (price, id)` or `(store_id, price, id)`) into a companion composite GiST index (`ambit_ckey_ops`)—and keeps them synchronized across future `CREATE INDEX` and `DROP INDEX` statements through a `ddl_command_end` `EventTrigger`.

### 4.2 64-Byte Composite Key Layout (`ambit_ckey_ops`)

Each mirrored B-tree index maintains one companion key column (`ambit_ckey`) updated atomically by a single C `BEFORE INSERT OR UPDATE` trigger:

- **Order-preserving 64-byte composite sort prefix (`sort_bytes[64]`):** Encodes up to 16 B-tree key columns `(col_1 ASC/DESC, col_2 ASC/DESC, ..., pk ASC/DESC)`—automatically appending a scalar primary key when absent—into 64 `memcmp`-ordered bytes across signed/unsigned integers (sign-bit flipped big-endian), IEEE-754 floats (`NaN` and sign normalized), `numeric`, `timestamptz`/`date`, `boolean`, `uuid`, and deterministic `text`/`varchar` (NULL-byte escaped with a truncation flag `AMBIT_CKEY_SORT_TRUNCATED` if a composite tuple exceeds 64 bytes). Descending columns bitwise-invert their encoded bytes so forward `memcmp` matches mixed `ASC`/`DESC` orderings directly.
- **Leaf entry ($80 + 8 \cdot n_{\mathrm{anc}}$ bytes):** Stores `(flags, n_anc, sort_len, sort_bytes[64], tin, anc_tins[0..n_anc-1])`, where `anc_tins[0]` is the row's own `tin` and `anc_tins[1..n_anc-1]` are its ancestors up to the root (capped at depth 16). At depth 6, one leaf entry occupies **128 bytes**—one physical index entry per table row.
- **Internal summary (680 bytes):** Summarizes every leaf in its GiST subtree with:
  1. exact 64-byte composite sort bounds `[min_sort[64], max_sort[64]]`,
  2. exact Euler coordinate bounds `[min_tin, max_tin]`,
  3. a **4,096-bit (512-byte) Bloom filter** using $h = 3$ 12-bit probes derived from SplitMix64, and
  4. a 1-byte `bloom_saturated` flag set whenever more than 85% of bits (3,480 of 4,096) are set or any descendant had a truncated ancestor chain.

Crucially, `penalty`, `picksplit`, and `sortsupport` partition the GiST tree **strictly by `sort_bytes[64]`**, ignoring `tin` during physical layout. Every internal page therefore covers a contiguous slice of the application's sort order while its `[min_tin, max_tin]` range and Bloom filter record which hierarchy subtrees appear inside that slice.

### 4.3 Plain-SQL Interception via `AmbitSubtreeIndexScan`

Developers write standard, unmodified SQL in either deployment track:

```sql
-- Track 1 (Stateless backend pool, zero RLS):
SELECT id, name, price
FROM products
WHERE ambit.visible(resource_id, $1, 'product.view')
ORDER BY price ASC, id ASC
LIMIT 20;

-- Track 2 (Scoped login or delegate role under FORCE RLS):
SELECT id, name, price
FROM products
ORDER BY price ASC, id ASC
LIMIT 20;
```

During query planning, `pg_ambit`'s `set_rel_pathlist_hook` inspects base relations that carry an authorization predicate—either explicit `ambit.visible(...)` (Track 1) or the RLS policy injected by `ambit.protect_table` (Track 2). It greedily matches leading equality predicates (`WHERE store_id = 5000` or `WHERE status = 'open'`) followed by the query's `ORDER BY` pathkeys (in forward or reverse index direction) and optional keyset cursor inequalities (`(price, id) > ($c1, $c2)` or expanded `OR`-of-`AND` cursors) against the table's mirrored `ambit_ckey_ops` indexes, injecting a `CustomPath` (`CustomScan (AmbitSubtreeIndexScan)`).

At execution start, `AmbitSubtreeIndexScan` resolves the caller's principal and active groups once in C (~50 $\mu$s), builds the sorted disjoint intervals $\mathcal{A}$ and ancestor Bloom probes $S_{\mathrm{probe}}$, encodes any leading equality prefix and range bound into 64-byte bounds, and runs Algorithm 1 directly over GiST buffer pages.

<!-- algorithm: AmbitSubtreeIndexScan best-first traversal with SortSupport tie-breaking. -->
```
ALGORITHM AmbitSubtreeIndexScan(gist_root, q, P)
  // q = (intervals A, probes S_probe, prefix, bound, rev, ssup)
  PQ <- min-heap ordered by (sort_bytes, internal_before_leaf)
  ExpandGistPage(gist_root, PQ, q)
  out <- empty list
  WHILE PQ not empty AND |out| < P:
    top <- pop-min(PQ)
    IF NOT top.is_leaf:
      ExpandGistPage(top.blkno, PQ, q)
      CONTINUE
    // Collect all leaves tied on 64-byte sort_bytes
    batch <- FetchVisibleHeapTuples(top.heap_tid)
    WHILE PQ not empty AND PQ.peek().is_leaf
          AND PQ.peek().sort_bytes == top.sort_bytes:
      peer <- pop-min(PQ)
      append FetchVisibleHeapTuples(peer.heap_tid) to batch
    IF |batch| >= 2:
      SortViaPostgresSortSupport(batch, q.ssup)
    FOR EACH row IN batch:
      append row to out
      IF |out| == P: RETURN out
  RETURN out

FUNCTION InternalPruned(in, q):
  IF NOT PrefixAndBoundOverlap(in.min_sort, in.max_sort, q):
    RETURN TRUE
  IF q.is_admin: RETURN FALSE
  IF |q.A| == 0: RETURN TRUE
  IF NOT IntervalOverlaps(in.min_tin, in.max_tin, q.A):
    RETURN TRUE
  IF q.use_bloom AND NOT in.bloom_saturated:
    FOR EACH s IN q.S_probe:
      IF BloomTest(in.bloom, s): RETURN FALSE
    RETURN TRUE
  RETURN FALSE

FUNCTION LeafMatches(leaf, q):
  IF NOT PrefixAndBoundMatch(leaf.sort_bytes, q):
    RETURN FALSE
  IF q.is_admin: RETURN TRUE
  RETURN BinarySearch(q.A, leaf.tin)
```

Two details in Algorithm 1 guarantee exact multi-column SQL semantics even for arbitrary-length strings and concurrent writes:

1. **Internal-before-leaf priority-queue invariant and `SortSupport` tie-breaking:** Whenever an internal GiST summary and a leaf entry share identical 64-byte `sort_bytes`, the priority queue pops the internal summary *first*. Consequently, when a leaf `top` is popped, every reachable leaf in the entire index sharing `top.sort_bytes` (for example, two strings sharing an identical 70-byte prefix) is *already sitting at the top of `PQ`*. `AmbitSubtreeIndexScan` drains that tied leaf group, fetches its MVCC-visible heap tuples, and sorts them using PostgreSQL's native collation-aware `SortSupport` comparators.
2. **Concurrent GiST page splits:** `ExpandGistPage` checks each child page's GiST Node Sequence Number (`NSN`) against the parent's `LSN`, automatically following right-links whenever a concurrent writer splits a GiST page mid-scan [@pg-gist].

Fig. 4 traces Algorithm 1 for Lee (`view products`, scope `{R1}`, `LIMIT 2`). Summary `N1` (`prices [1, 2]`) is popped first and skipped immediately because neither its Euler bound nor its ancestor Bloom filter matches `R1`. Summary `N2` (`prices [3, 5]`) matches `R1`, yields `p1` and `p3`, and stops at `LIMIT 2` without touching `N3`.

![Figure 4. Best-first traversal inside AmbitSubtreeIndexScan for Lee (ORDER BY price ASC, id ASC LIMIT 2 in region R1). Child N1 is popped first because it holds the lowest prices, then skipped immediately because neither its Euler bound nor its ancestor Bloom filter matches R1. Child N2 returns p1 and p3, and N3 is never read.](figures/gist-search-trace.svg)

### 4.4 Why Internal Bloom Filters Store Ancestors Only

A subtle saturation problem arises if `union` hashes every `anc_tins` entry—including each product's *own* unique `tin`—into internal Bloom filters.

With sorted bottom-up packing (~90% page fill), an 8 KB leaf page holds ~52 composite leaf tuples (at 128 bytes plus tuple header at depth 6), and an 8 KB internal page holds 10–11 internal summaries (at 680 bytes each). Consequently, a **Level-1** internal summary covers ~52 products, a **Level-2** summary covers ~570 products, and a **Level-3** summary covers ~6,200 products.

For a Bloom filter of $m = 4{,}096$ bits and $h = 3$ hashes [@bloom70], the expected fraction of bits set to 1 after inserting $n$ distinct keys is:

$$f(n) = 1 - \left(1 - \frac{1}{m}\right)^{h n} \approx 1 - e^{-h n / m}.$$

- **Full-ancestry Bloom (including each product's own ID):** At Level 2 (~570 products across ~550 stores and ~280 regions), hashing product IDs plus ancestors inserts $n \approx 1{,}460$ keys ($f \approx 65.7\%$), and by Level 3 (~6,200 products) inserts $n > 11{,}000$ keys ($f > 99.9\%$, completely saturated). Even worse, for narrower trees or larger fan-outs (~1,100 products per Level-2 summary), $n \approx 2{,}650$ exceeds the 85% saturation cutoff already at Level 2.
- **Ancestor-only Bloom (omitting each leaf's own ID):** Whenever a leaf has a parent (`n_anc > 1`), `union` hashes only strict ancestors (`anc_tins[1..n_anc-1]`), omitting `anc_tins[0]`. Every unique product ID disappears from internal filters: Level-2 load drops to $n \approx 890$ ($f(890) \approx 47.9\% \ll 85\%$), keeping Level-2 summaries unsaturated with a low three-probe false-positive rate ($0.479^3 \approx 11\%$).

**Handling direct grants on individual leaves with zero false negatives.** Because a product's own `tin` is omitted from internal Bloom filters, we map direct leaf grants to parent probes when building $S_{\mathrm{probe}}$:

- If a grant sits on a container above the target resource type (store, region, chain, division, root), that container appears at index $\ge 1$ in every descendant's `anc_tins`, so we add `tin(grant)` to $S_{\mathrm{probe}}$.
- If a grant sits directly on a *strict leaf resource type* (such as `product`), its parent sits at `anc_tins[1]`; we add `parent_tin(grant)` to $S_{\mathrm{probe}}$ and deduplicate.
- If a permission is untyped or applies to a self-referential type, we add **both** `tin(grant)` and `parent_tin(grant)`.
- If the deduplicated probe count exceeds 256 (for instance, 10,000 direct grants scattered across thousands of stores), we disable Bloom probing (`use_bloom = false`) and rely on interval bounds and leaf binary search.

---

## 5. Correctness and Complexity

### 5.1 Zero False Negatives

**Theorem 1 (Zero False Negatives).** *Let $r \in T$ be a row whose leaf key lies in the GiST subtree rooted at internal summary $u$. If $r$ satisfies Definition 1 and prefix/cursor bounds for query $q$, then `InternalPruned(u, q)` returns `false`.*

*Proof.* First, `u.min_sort` and `u.max_sort` bound the 64-byte order-preserving prefix of every leaf in $u$'s subtree; since $r$ matches the leading equality prefix and follows any conservative keyset cursor bound on the first sort column, `PrefixAndBoundOverlap` passes. Second, if `q.is_admin`, `InternalPruned` immediately returns `false`; otherwise $\mathrm{tin}(\mathrm{res}(r)) \in \mathcal{A}$, and because $u.\mathrm{min\_tin} \le \mathrm{tin}(\mathrm{res}(r)) \le u.\mathrm{max\_tin}$, $[u.\mathrm{min\_tin}, u.\mathrm{max\_tin}]$ overlaps $\mathcal{A}$.

Third, suppose Bloom checking runs (`q.use_bloom = true` and `u.bloom_saturated = 0`). Because `u.bloom_saturated = 0`, no descendant leaf had a truncated ancestor chain, so `leaf.anc_tins` holds the full path $\mathrm{anc}(\mathrm{res}(r))$. By Definition 1, some active grant at $x \in \mathrm{anc}^{+}(\mathrm{res}(r))$ authorizes $r$, so $\mathrm{tin}(x) = \mathrm{leaf.anc\_tins}[j]$ for some $j \ge 0$:

- *Case 1 ($j \ge 1$):* $x$ is a strict ancestor of $\mathrm{res}(r)$, so `union` hashed $\mathrm{tin}(x)$ into `u.bloom` (propagated upward by bitwise OR), and either $\mathrm{tin}(x) \in S_{\mathrm{probe}}$ or a higher qualifying ancestor on the same path is in both $S_{\mathrm{probe}}$ and `u.bloom`.
- *Case 2 ($j = 0$, $n_{\mathrm{anc}} = 1$):* $\mathrm{res}(r)$ is a root resource; `union` hashes `anc_tins[0]` whenever $n_{\mathrm{anc}} = 1$, and $\mathrm{tin}(x) \in S_{\mathrm{probe}}$.
- *Case 3 ($j = 0$, $n_{\mathrm{anc}} > 1$):* $x = \mathrm{res}(r)$ has parent $y = \mathrm{parent}(x)$, so $\mathrm{tin}(y) = \mathrm{leaf.anc\_tins}[1]$ was hashed into `u.bloom`, and by Section 4.4 $\mathrm{tin}(y) \in S_{\mathrm{probe}}$ (unless covered by Case 1).

In every case, at least one probe $s \in S_{\mathrm{probe}}$ was added to `u.bloom`. Because a Bloom filter has zero false negatives [@bloom70], `BloomTest` returns `true`, so `InternalPruned(u, q)` returns `false`. $\square$

### 5.2 Exactness and Soundness

**Theorem 2 (Exactness and Soundness).** *When every row's composite key reflects the current resource tree, Algorithm 1 returns the exact authorized sorted page of Definition 2; furthermore, every returned row satisfies Definition 1 regardless of index state.*

*Proof.* In Track 1, PostgreSQL evaluates the `LEAKPROOF` predicate `ambit.visible` against $\mathcal{A}$, and in Track 2 `FORCE ROW LEVEL SECURITY` evaluates the exact interval predicate against $\mathcal{A}$ under the same MVCC transaction snapshot; thus no unauthorized row can ever be returned (*soundness*). For *exactness*, the 64-byte encoding is order-preserving ($K(r_1) \prec_d K(r_2) \implies \mathrm{sort\_bytes}(r_1) \le_{\mathrm{dir}} \mathrm{sort\_bytes}(r_2)$). Because internal pages carry exact `min_sort`/`max_sort` bounds and expand before leaves with equal `sort_bytes`, `AmbitSubtreeIndexScan` pops leaves in non-decreasing `sort_bytes` order and collects every reachable leaf sharing an identical 64-byte prefix into one batch before sorting that batch with PostgreSQL `SortSupport`. By Theorem 1, no qualifying leaf is pruned, so stopping at `LIMIT P` yields the exact Definition 2 page. $\square$

### 5.3 Multi-Axis Complexity Comparison

**Theorem 3 (Cost Bounds).** *Let $B_L$ be the GiST leaf page capacity ($\approx 52$ composite entries per 8 KB page at $D=6$), $I$ the number of mirrored sort indexes, and $p_{\mathrm{fp}}(u) \le 1 - (1 - (1 - e^{-h n_{\mathrm{anc}}(u)/m})^h)^{|S_{\mathrm{probe}}|}$ the Bloom false-positive probability at internal summary $u$. Then:*

1. **Storage:** Each mirrored sort index holds $N$ leaf entries of size $80 + 8D$ bytes, using $O(N \cdot (1 + D / B_L))$ pages—one entry per row, versus $O(N \cdot D)$ physical rows per sort ordering under ancestor projections [@projections].
2. **Reads:** Resolving groups and building $\mathcal{A}$ runs once per scan in $O((G + |\mathcal{D}|) \log(G + |\mathcal{D}|))$ time. For $k \le 256$ scopes, unsaturated Bloom pruning skips unauthorized sort buckets in $O(1)$ per bucket, yielding $O(P \log N + P_{\mathrm{fp}})$ page visits and **$O(1)$ scaling in tree depth $D$**.
3. **Writes, Deactivations, and Moves:** Inserting one row writes one heap row and one GiST entry per mirrored index in $O(I \log N)$ time with amortized $O(1)$ Euler gap allocation. Deactivating or reactivating a subtree updates **one** resource row ($O(1)$, zero application rows rewritten). Moving a subtree covering $N_x$ rows refreshes those $N_x$ keys in $O(N_x \cdot I \log N)$ time.

**Table 2. Asymptotic Big-O comparison across workload axes ($N$: rows, $D$: depth, $\sigma$: selectivity, $k$: minimal grants, $P$: page size, $I$: indexed sort orderings, $N_x$: rows in a moved or inactive subtree).**

| Workload axis | Plain PostgreSQL RLS [@shrbac] | Ancestor projections [@projections] | Subtree-aware GiST (ours) |
| --- | --- | --- | --- |
| Read (uniform selectivity $\sigma$) | $O((P/\sigma) \cdot D)$ | $O(k \cdot P \log k + P \cdot D)$ | $O(P \log N + P_{\mathrm{fp}})$, **$O(1)$ in $D$** |
| Read (far-end tail or mid-tree) | $O(N \cdot D)$ | $O(k \cdot P \log k + P \cdot D)$ | $O(P \log N + P_{\mathrm{fp}})$ |
| Read (moderate fan-out $k \le 256$) | $O((P/\sigma) \cdot D)$ | $O(k \cdot P \log k)$ ($k$-way merge) | $O(P \log N + P_{\mathrm{fp}}(k))$ |
| Storage per sort ordering | $O(N)$ (B-tree only) | $O(N \cdot D)$ ($D+1$ copies/row) | $O(N \cdot (1 + D/B_L))$ (1 entry/row) |
| Single row insert | $O(I \log N)$ | $O(I \cdot D \log(ND))$ | $O(I \log N)$ |
| Deactivate / reactivate subtree | $O(1)$ | $O(N_x \cdot I \cdot D \log(ND))$ | **$O(1)$** (0 rows rewritten) |
| Move subtree ($N_x$ rows) | $O(1)$ | $O(N_x \cdot I \cdot D \log(ND))$ | $O(N_x \cdot I \log N)$ |
| SQL interface & boundary | Plain SQL + in-DB RLS | Custom ORM shadow queries | **Plain SQL** (Stateless or `FORCE RLS`) |

---

## 6. Implementation in PostgreSQL

We implemented this design in C11 as **AmbitDB** (`pg_ambit 1.3`) for PostgreSQL 17 [@ambitdb]. Fig. 5 illustrates how one in-database authorization graph and composite GiST engine serve both stateless backend pools and untrusted direct connections.

![Figure 5. In-engine PostgreSQL 17 architecture. Both stateless backend pools (using ambit.visible) and connection-bound roles (per-principal direct logins and PostgREST delegate pools under FORCE ROW LEVEL SECURITY) share one C principal/group resolver, DDL EventTrigger B-tree mirroring, and the AmbitSubtreeIndexScan custom scan executor.](figures/engine-architecture.svg)

### 6.1 Two Composable Plain-SQL Execution Tracks

Real deployments span two distinct client trust models, and `pg_ambit 1.3` supports both over the same catalog and indexes:

1. **Track 1 — Stateless Backend Mode (`ambit.index_table` + `ambit.visible`):** Backend services (`.NET`, Python, TypeScript, Go) connect with one standard PostgreSQL connection pool, enable zero RLS policies, and pass `(principal_id, permission)` explicitly in stateless calls (`WHERE ambit.visible(resource_id, $1, 'products.read')`). Because no session state is mutated on the connection, connection-pool identity bleed is impossible, and external identity providers (Auth0, Clerk, Entra ID, Okta) require zero user-synchronization webhooks because `ambit.grant_role` and `ambit.add_group_member` automatically upsert missing principal records.
2. **Track 2 — Scoped Connections and Mandatory `FORCE RLS` (`ambit.protect_table`):** For direct SQL clients, BI tools, autonomous AI agents, and backendless PostgREST + OIDC frontends, `ambit.protect_table` enables `FORCE ROW LEVEL SECURITY` alongside `BEFORE` triggers enforcing verb and column-level write permissions. Calling `ambit.create_principal_login(principal_id, scope_resource_id, read_only)` mints a dedicated `NOSUPERUSER NOBYPASSRLS` PostgreSQL login permanently bound in `ambit.db_roles` to that principal and optional subtree ceiling. For pooled `delegate` roles, active transaction identity lives strictly in **backend C process memory**—unmodifiable via SQL `SET` or `set_config()` and cleared unconditionally on `COMMIT`, `ABORT`, and `ROLLBACK TO SAVEPOINT`.

### 6.2 Automatic Index Mirroring and Bottom-Up Sorted Builds

Attaching a `ddl_command_end` `EventTrigger` on `CREATE INDEX`, `DROP INDEX`, `ALTER TABLE`, and `DROP TABLE` keeps companion `ambit_ckey_ops` GiST indexes automatically synchronized as application schemas evolve. Supplying a `sortsupport` comparator on `ambit_ckey_ops` ordering leaves by `(sort_bytes[64], tin)` activates PostgreSQL's bottom-up sorted GiST builder [@pg-gist], packing 1,000,000 composite leaf entries at depth 6 into **146.84 MB** and building the entire 1,000,000-row GiST index via `REINDEX` in **4.03 seconds**.

### 6.3 Concurrent Writes, Sparse Leaf Gaps, and Atomic Moves

To sustain parallel writes without global lock serialization, ordinary resource inserts acquire a *shared* tree-level advisory lock plus an *exclusive* per-parent advisory lock hashed by `parent_id`, allowing inserts into distinct stores to proceed concurrently while full-tree rebuilds acquire the tree-level lock exclusively. Strict leaf resource types allocate exact **width-2** Euler intervals (supporting over $10^{12}$ inserts per parent container before local respacing), and subtree moves (`UPDATE ambit.resources SET parent_id = ...`) refresh affected descendant composite keys atomically inside the moving transaction.

---

## 7. Evaluation

### 7.1 Setup, Datasets, and Exactness Verification

We evaluate `pg_ambit 1.3` across five questions: (RQ1) how plain-SQL Track 1 and Track 2 execution compare to native PostgreSQL RLS and ancestor projections at 1,000,000 rows; (RQ2) what each pruning layer contributes in a controlled ablation; (RQ3) how latency and buffer work scale across table size $N$, tree depth $D$, grant fan-out $k$, and page/cursor depth $P$; (RQ4) what the storage, build time, write, move, and concurrency costs are; and (RQ5) where high-fan-out boundaries appear.

**Platform and baselines.** All experiments ran on an Apple M1 Max (10 cores, 32 GB RAM) inside Docker running PostgreSQL 17.12 (`shared_buffers = 512MB`, `work_mem = 64MB`). Alongside median execution time (`EXPLAIN (ANALYZE, BUFFERS, FORMAT JSON)`), we report **8 KB buffer hits** (`shared_hit + shared_read`) as a hardware-independent measure of tree work. We compare four PostgreSQL 17 modes plus published ancestor-projection medians [@projections]:

- **Plain RLS (`ambit.accessible`):** `FORCE ROW LEVEL SECURITY` over normal B-tree indexes with per-row C hierarchy checks (no GiST).
- **Native SQL RLS:** Pure vanilla PostgreSQL `FORCE ROW LEVEL SECURITY` using an inline SQL `EXISTS` query over `resources`, `grants`, and recursive `group_members` (zero `pg_ambit` C functions).
- **AmbitDB Track 1 (Stateless Plain SQL):** `ambit.index_table` + `WHERE ambit.visible(resource_id, $1, 'products.read') ORDER BY price ASC, id ASC LIMIT P` on one normal connection (zero RLS).
- **AmbitDB Track 2 (`FORCE RLS` Plain SQL):** `ambit.protect_table` + unmodified `SELECT id, price, name FROM products ORDER BY price ASC, id ASC LIMIT P`.

**Datasets and verification.** Our deterministic suite builds five hierarchies: `10k` ($D=6$), `100k` ($D=3$), `100k` ($D=6$), `102.4k` ($D=12$, 1,024 binary-tree stores), and `1M` ($D=6$, `1,010,556` resources across 5 divisions, 50 chains, 500 regions, 10,000 stores, and 1,000,000 products—matching [@projections]). At 1,000,000 rows, three callers have all of their products shifted `+1000.0` to the far high-price tail: `store:200` (100 rows), `store:5000` (100 rows at the exact midpoint of the tree), and `chain:50` (20,000 rows at the high-`tin` tail). Every Track 1 and Track 2 query asserted in `EXPLAIN` that PostgreSQL selected `Custom Scan (AmbitSubtreeIndexScan)` and verified 100% exact `(id, price)` equality against an independent ground-truth Euler SQL query.

### 7.2 1,000,000-Row Comparison Across Tree Positions and Access Modes

Table 3 compares all modes across 13 callers on 1,000,000 products (`ORDER BY price ASC, id ASC LIMIT 20`).

**Table 3. First page of 20 products sorted by price on 1,000,000 products (depth 6), using unmodified SQL (`ORDER BY price ASC, id ASC LIMIT 20`).**

| Caller / Tree Position (visible rows) | Plain RLS (ms / bufs) | Native SQL RLS (ms) | Proj. [@projections] (ms) | Track 1 Stateless (ms / bufs) | Track 2 `FORCE RLS` (ms / bufs) | Track 2 Speedup vs. Plain RLS |
| --- | ---: | ---: | ---: | ---: | ---: | ---: |
| Administrator (1,000,000) | 1.08 (164) | 1,493.54 | 14.0 | **1.53** (224) | **0.54** (75) | 2.0x (25.8x vs. Proj.) |
| Division manager (200,000) | 1.37 (509) | 1,142.79 | --- | **1.55** (225) | **0.56** (76) | 2.4x |
| Region manager via group (2,000) | 70.01 (49,751) | 1,664.79 | 18.6 | **1.51** (255) | **0.65** (107) | 108x (28.7x vs. Proj.) |
| Early store `store:1` (100) | --- | 1,307.29 | --- | **1.70** (287) | **0.67** (135) | 1,960x vs. SQL RLS |
| Uniform mid-tree store `store:4999` (100) | 1,283.69 (927,472) | 1,213.14 | 22.6 | **1.50** (282) | **0.68** (134) | 1,902x (33.5x vs. Proj.) |
| Far-end store `store:200` (100) | 6,750.56 (4,923,591) | 2,131.19 | --- | **2.10** (473) | **1.09** (321) | 6,193x |
| Far-end mid-tree store `store:5000` (100) | 6,797.00 (4,922,341) | 2,050.73 | --- | **2.20** (688) | **1.21** (540) | 5,622x |
| Far-end tail chain `chain:50` (20,000) | 6,675.47 (4,903,451) | 2,061.57 | 16.4 | **1.54** (230) | **0.55** (78) | **12,204x** (30.0x vs. Proj.) |
| Sparse single product leaf (1) | --- | 2,046.71 | --- | **2.11** (447) | **1.19** (375) | 1,714x vs. SQL RLS |
| Deactivated subtree (0 rows) | --- | 1,705.33 | --- | **0.79** (71) | **0.49** (54) | 3,516x vs. SQL RLS |
| Deactivated 50% region (1,000) | --- | 1,066.15 | --- | **1.67** (300) | **0.76** (147) | 1,408x vs. SQL RLS |
| Scoped DB login (1 store, 100) | --- | --- | --- | --- | **0.75** (154) | --- |
| Leading equality (`WHERE store_id = 4999`) | 0.94 (158) | **0.56** | 12.8 | **1.41** (222) | **0.63** (74) | 1.5x (20.2x vs. Proj.) |

Every single Track 2 scenario completes in **0.49–1.21 ms** (54–540 buffer hits), and every stateless Track 1 scenario completes in **0.79–2.20 ms** (the ~0.9 ms Track 1 delta reflects stateless per-statement group resolution plus `LEAKPROOF` `ambit.visible` verification on the 20 returned tuples):

- **Far-end 20,000-row tail (`chain:50`) and mid-tree far-end stores (`store:200`, `store:5000`):** Track 2 finishes in **0.55 ms**, **1.09 ms**, and **1.21 ms** respectively—**5,600x to 12,200x faster** than Plain RLS (6.68–6.80 s, 4.9 million buffers), **1,700x to 3,700x faster** than pure inline Native SQL RLS (2.05–2.13 s), and eliminating the 964 ms fallback cliff of 1D `_ambit_tin` indexes.
- **Zero-row deactivated subtrees and single-leaf grants:** A caller granted only on a deactivated store returns 0 rows in **0.49 ms** (54 buffers) instead of scanning all 1,000,000 rows (1.71 s), and a single-product leaf grant among 1,000,000 rows returns in **1.19 ms** via parent-probe Bloom pruning.
- **Leading equality composition (`WHERE store_id = 4999`):** Because `(store_id, price, id)` is automatically mirrored into its own `ambit_ckey_ops` index, `AmbitSubtreeIndexScan` seeks directly to the encoded `store_id = 4999` prefix in **0.63 ms** (74 buffers)—2.5x faster than non-composite GiST filtering (1.60 ms, 492 buffers).

### 7.3 Controlled Pruning Ablation

To isolate what each pruning layer contributes on the exact same 1,000,000-row composite GiST index, we toggled `ambit.gist_prune_mode` across *sort-only*, *Euler-only*, and *full (Euler + Bloom)*. Table 4 and Fig. 6 report the results.

**Table 4. Controlled pruning ablation on 1,000,000 products (depth 6, Track 2 plain SQL): median latency and 8 KB buffer hits.**

| Caller | Plain RLS | GiST sort-only | GiST Euler-only | GiST full (Euler+Bloom) | Bloom gain |
| --- | ---: | ---: | ---: | ---: | ---: |
| Administrator | 1.04 ms (164) | 0.55 ms (75) | 0.53 ms (75) | **0.55 ms (75)** | 1.0x |
| Region manager | 68.48 ms (49,751) | 1.17 ms (260) | 1.16 ms (260) | **0.65 ms (107)** | 1.8x (2.4x bufs) |
| Uniform store | 1,273.11 ms (927,472) | 11.06 ms (3,555) | 11.73 ms (3,555) | **0.70 ms (134)** | **16.7x** (26.5x bufs) |
| Far-end store (`store:200`) | 6,750.56 ms (4,923,591) | 56.59 ms (18,572) | 15.50 ms (5,529) | **1.07 ms (321)** | **14.5x** (17.2x bufs) |
| Mid-tree far-end (`store:5000`) | 6,672.63 ms (4,922,341) | 57.80 ms (18,564) | 58.86 ms (18,534) | **1.09 ms (540)** | **54.2x** (34.3x bufs) |
| High-price tail (`chain:50`) | 6,642.55 ms (4,903,451) | 56.12 ms (18,498) | **0.59 ms (78)** | **0.57 ms (78)** | 1.0x (Euler: 237x) |
| 100 stores ($k=100$) | 13.42 ms (9,706) | 1.39 ms (918) | 1.39 ms (918) | **1.39 ms (907)** | 1.0x |

[Chart ablation, Figure 6: Controlled ablation of 8 KB buffer hits (log scale) on 1,000,000 products. Euler bounds alone skip the right-edge tail chain (18,498 down to 78 buffers) but miss the middle-of-tree store (18,534 buffers); adding ancestor-only Bloom filters reduces middle-of-tree store buffers by 34.3x (down to 540).]

The ablation confirms Section 3.3 directly: Euler `[min_tin, max_tin]` bounds alone cut `chain:50` buffers **237x** (`18,498` to `78`), yet save only 30 of 18,564 buffers on mid-tree `store:5000` (58.86 ms). Adding ancestor-only Bloom filters cuts `store:5000` buffers **34.3x** (`18,534` to `540`) and latency **54.2x** (`58.86` to `1.09 ms`), and cuts uniform-store buffers **26.5x** (`3,555` to `134`).

### 7.4 Scaling Across Table Size, Depth, Grant Fan-Out, and Deep Cursors

Table 5 and Fig. 7 evaluate each Big-O axis independently:

- **Table size $N$ (10k to 1M, $D=6$):** Over a 100x increase in $N$, Plain RLS slows down 220x–250x (5.83 to 1,283.7 ms on a uniform store; 27.14 to 6,797.0 ms on a mid-tree far-end store), while Track 2 stays at **0.49–0.68 ms** and **0.40–1.21 ms** (Fig. 1(b)).
- **Hierarchy depth $D$ ($D=3, 6, 12$ at $N \approx 100\text{k}$):** Quadrupling tree depth leaves read latency flat—0.77, 0.48, and 0.57 ms on a uniform store, and 0.47, 0.46, and 0.54 ms on a mid-tree far-end store—confirming **$O(1)$ read scaling in depth $D$**.
- **Grant fan-out $k$ ($k = 1$ to $500$ stores at $N = 1\text{M}$):** Across $k = 1, 8, 64, 100, 256, 500$ granted stores (Fig. 7), Track 2 scales smoothly from **0.68 ms** ($k=1$) and **0.73 ms** ($k=8$) to **1.12 ms** ($k=64$), **2.44 ms** ($k=256$), and **3.75 ms** ($k=500$)—10x to 22x faster than ancestor projections (15.5–38.9 ms).
- **Page size and deep keyset cursor ($P = 10, 20, 50, 200$, page 100):** Seeking directly to **page 100** (`OFFSET`-free keyset cursor after 1,980 authorized rows) takes **0.70 ms** (100 buffers) in Track 2 and **1.77 ms** in Track 1—matching page 1 (**0.67 ms**, 107 buffers)—while $P = 200$ completes in **1.87 ms** (605 buffers).

**Table 5. Multi-axis plain-SQL scaling across table size $N$, hierarchy depth $D$, grant fan-out $k$, and page/cursor size $P$.**

| Axis | Setting | Workload | Plain RLS | Track 1 (ms) | Track 2 (ms / bufs) |
| --- | --- | --- | ---: | ---: | ---: |
| Size $N$ ($D=6$) | $N = 10\text{k}$ | Uniform store / Mid-tree far | 5.8 ms / 27.1 ms | 1.115 / 1.026 | **0.490 / 0.396** (83 / 67) |
| Size $N$ ($D=6$) | $N = 100\text{k}$ | Uniform store / Mid-tree far | 82.5 ms / 377.5 ms | 1.142 / 1.263 | **0.479 / 0.457** (112 / 80) |
| Size $N$ ($D=6$) | $N = 1\text{M}$ | Uniform store / Mid-tree far | 1,283.7 ms / 6,797.0 ms | 1.500 / 2.200 | **0.675 / 1.209** (134 / 540) |
| Depth $D$ ($N\approx 100\text{k}$) | $D = 3$ | Uniform store / Mid-tree far | --- | 1.460 / 1.095 | **0.773 / 0.468** (108 / 80) |
| Depth $D$ ($N\approx 100\text{k}$) | $D = 6$ | Uniform store / Mid-tree far | --- | 1.142 / 1.263 | **0.479 / 0.457** (112 / 80) |
| Depth $D$ ($N\approx 100\text{k}$) | $D = 12$ | Uniform store / Mid-tree far | --- | 1.490 / 1.295 | **0.566 / 0.535** (114 / 82) |
| Fan-out $k$ ($N=1\text{M}$) | $k = 1 / 8 / 64$ stores | First page ($P=20$) | --- | 1.672 / 1.800 / 2.888 | **0.683 / 0.734 / 1.119** |
| Fan-out $k$ ($N=1\text{M}$) | $k = 100 / 256 / 500$ stores | First page ($P=20$) | --- | 3.273 / 5.146 / 8.358 | **1.326 / 2.444 / 3.753** |
| Pagination ($N=1\text{M}$) | $P = 10 / 50 / 200$ | First page (Region mgr) | --- | 1.618 / 1.911 / 3.226 | **0.577 / 0.854 / 1.871** |
| Cursor depth ($N=1\text{M}$) | Page 1 / Page 5 / **Page 100** | Keyset cursor ($P=20$) | --- | 1.618 / 1.737 / 1.766 | **0.668 / 0.665 / 0.699** |

[Chart fansweep, Figure 7: Grant fan-out scaling from 1 to 500 granted stores on 1,000,000 products (log-log scale) across Ancestor projections, plain-SQL Track 1 (stateless visible), and plain-SQL Track 2 (FORCE RLS).]

### 7.5 Storage, Build Time, Writes, Moves, and Concurrency

Table 6 reports storage, sorted GiST build times, write latencies, and 8-worker concurrent throughput across all five datasets (note that writes maintain *three* mirrored composite GiST indexes simultaneously on `products`: primary key, `(price, id)`, and `(store_id, price, id)`). At 1,000,000 rows ($D=6$), one composite `(price, id)` Sort+Bloom GiST index occupies **146.84 MB** (**4.81x smaller** than the 706 MB `(Price, Id)` ancestor projection of [@projections]) and builds via sorted `REINDEX` in **4.03 s** (**13.6x faster** than projections' 55 s). Quadrupling depth from $D=3$ to $D=12$ at ~100k rows grows the composite GiST index by only **1.71x** (11.88 to 20.32 MB), versus 4x for projections. Stateless Track 1 single-row inserts take **2.41–3.80 ms** (3.80 ms at 1M rows vs. 5.7 ms for projections), and 8 concurrent workers inserting across distinct stores sustain **1,035–1,408 rows/s**.

**Table 6. Storage, sorted GiST build time (`REINDEX`), write latency (maintaining 3 mirrored composite indexes), 8-worker concurrency, and subtree moves across all five datasets. A single 1M `(Price, Id)` ancestor projection occupied 706 MB and built in 55 s [@projections].**

| Dataset ($N$, $D$) | B-tree (MB) | GiST (MB) | Build (s) | Track 1 Ins (ms) | Track 2 Ins (ms) | 8-Worker (rows/s) | Subtree Move (ms / rows) |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| 10,000 rows ($D=6$) | 0.32 | 1.45 | 0.02 | 2.49 | 5.58 | 1,244.6 | 256.8 (500) |
| 100,000 rows ($D=3$) | 3.03 | 11.88 | 0.22 | 2.41 | 4.30 | 1,408.1 | 222.5 (100) |
| 100,000 rows ($D=6$) | 3.03 | 14.70 | 0.22 | 3.49 | 5.46 | 1,304.7 | 686.6 (1,000) |
| 102,400 rows ($D=12$) | 3.10 | 20.32 | 0.14 | 3.30 | 7.22 | 1,141.6 | 1,044.8 (1,600) |
| 1,000,000 rows ($D=6$) | 30.10 | **146.84** | **4.03** | **3.80** | **6.42** | **1,035.2** | **1,631.0** (2,000) |

### 7.6 Threats to Validity

All experiments ran on one machine with warm shared buffers; hardware-independent buffer counts (78–540 buffers versus 927k–4.92M buffers) confirm that cold-storage I/O widens the gap further. Comparisons against ancestor projections cite published PostgreSQL 16 medians [@projections] on the identical 1,000,000-row hierarchy and Apple Silicon class. Finally, when bulk-attaching `ambit.index_table` or `ambit.protect_table` to an already-populated multi-million-row table, running `VACUUM FULL` or `REINDEX` once after the initial backfill reclaims pre-update tuple versions so the GiST index packs strictly live rows; tables indexed during normal schema migrations before data ingestion pack live rows automatically without backfill bloat.

---

## 8. Related Work

**Database-native scoped RBAC.** Classic RBAC96 [@sandhu96] and the NIST RBAC standard [@ferraiolo01] organize *roles* hierarchically over flat resources. ROBAC [@robac], resource-hierarchy RBAC [@rrbac], and Azure RBAC [@azure-overview] attach role assignments to nodes of a hierarchy. SHRBAC [@shrbac] enforced scoped RBAC inside SQL through an inline ancestor walk, and ancestor-partitioned projections [@projections], [@sqlos] accelerated sorted pagination by materializing one sorted copy per ancestor. Our composite GiST index removes the $O(D)$ storage/write multiplier while preserving unmodified SQL in both stateless and `FORCE RLS` deployments.

**Multi-tenant filtered search indexing.** The closest algorithmic relative in the database literature is **Curator** [@curator], an in-memory multi-tenant vector index that places per-tenant Bloom filters inside internal nodes of a clustering tree so filtered search can skip irrelevant subtrees. Our index adapts internal-node membership filtering to relational hierarchies: (i) ancestor-only Bloom hashing with parent-probe derivation prevents upper-level filter saturation across multi-level trees; (ii) 64-byte composite sort keys plus `SortSupport` tie-breaking guarantee exact multi-column SQL sort semantics and keyset pagination with interval subtraction for inactive subtrees; and (iii) WAL-logged PostgreSQL GiST storage integrates directly with `set_rel_pathlist_hook` and `FORCE ROW LEVEL SECURITY`.

**Authorization services, policy compilers, and RLS.** Zanzibar [@zanzibar], OpenFGA [@openfga-config], [@openfga-disc], and SpiceDB [@authzed-list] serve fast point checks over relationship graphs, while list endpoints return unordered sets subject to server deadlines. AuthZed Materialize [@authzed-materialize] and Auth0 FGA [@auth0-search] stream precomputed permissions asynchronously into application databases, trading single-transaction ACID consistency for local SQL sorting. Policy compilers such as Oso [@oso], Cerbos [@cerbos], and OPA [@opa], along with PostgreSQL RLS [@stonebraker], [@pg-rls], [@supabase], translate policies into SQL `WHERE` predicates—which still face the scan-versus-sort trade-off of Section 2.3 unless paired with a subtree-aware sort index.

**GiST and tree encodings.** Hellerstein et al. introduced GiST [@hellerstein95], and PostgreSQL added kNN priority-queue search and bottom-up `sortsupport` bulk loading [@pg-gist]. Euler tour / nested intervals [@dietz82], [@tropashko] and closure tables [@karwin] keep subtrees contiguous along the *tree* axis, whereas our composite GiST index bridges *application sort order* and *tree membership* inside one balanced index.

---

## 9. Limitations and Future Work

Four boundaries mark clear areas for future optimization:

- **Extreme scattered leaf fan-out ($k > 256$ distinct parent containers).** While up to 500 container grants complete in 3.75 ms at 1,000,000 rows, a caller holding 10,000 direct single-product grants scattered across thousands of distinct stores disables Bloom probing (`> 256` probes) and currently checks heap tuples along the priority queue in `AmbitSubtreeIndexScan` (102.8 ms at 1,000,000 rows, still 3.8x faster than projections' 390.2 ms). Decompressing leaf `tin` values directly from the GiST index tuple before fetching the heap page would cut those heap buffer touches by an order of magnitude.
- **Very deep hierarchies ($D > 16$).** Trees deeper than 16 levels set `bloom_saturated = 1` and fall back to Euler-bound pruning (preserving zero false negatives at higher mid-tree scan cost).
- **Unordered full-text trigram search under Track 2 RLS.** Under Track 2 `FORCE ROW LEVEL SECURITY`, PostgreSQL evaluates security barriers before non-`LEAKPROOF` operators such as `ILIKE '%term%'`, preventing unordered `pg_trgm` GIN pushdown (note that in Track 1 stateless mode there is no RLS barrier, so `pg_trgm` GIN indexes run at full native speed, and ordered `ORDER BY created_at DESC LIMIT 20` searches use `AmbitSubtreeIndexScan` in both tracks).
- **Large subtree moves.** Moving a 2,000-product region across three mirrored composite indexes takes 1.63 s; moving a 200,000-product division scales linearly as $O(N_x \cdot I \log N)$ and is best scheduled as a batched background operation.

---

## 10. Conclusion

Under scoped role-based access control over a resource hierarchy, sorted pagination collides with single-dimension B-tree indexes: plain PostgreSQL Row-Level Security scans up to $N$ rows in sort order (taking up to 6.80 seconds on 1,000,000 products), while duplicating every row under every ancestor multiplies storage and write work by tree depth $D$. By automatically mirroring standard SQL B-tree indexes into 64-byte composite GiST keys summarized by Euler interval bounds and 4,096-bit ancestor-only Bloom filters—and intercepting unmodified `ORDER BY ... LIMIT P` queries in a custom scan planner hook—PostgreSQL skips unauthorized subtrees in constant time across both stateless backend pools and mandatory `FORCE ROW LEVEL SECURITY` connections. On 1,000,000 products, plain-SQL sorted pages complete in 0.49–1.21 ms under `FORCE RLS` (up to 12,200x faster than plain RLS), stay flat across depths 3 to 12 and deep page-100 keyset cursors, occupy 4.8x less space than ancestor projections, and build in 4.03 seconds.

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
