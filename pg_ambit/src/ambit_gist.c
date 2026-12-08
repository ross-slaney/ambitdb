/*
 * Copyright (c) 2026 Genius Technology, Inc.
 * SPDX-License-Identifier: AGPL-3.0-only OR LicenseRef-AmbitDB-Commercial
 */
#include "ambit.h"

#include <float.h>
#include <math.h>
#include "access/stratnum.h"
#include "catalog/pg_type.h"
#include "nodes/nodeFuncs.h"
#include "port/pg_bitutils.h"
#include "utils/array.h"
#include "utils/selfuncs.h"
#include "utils/sortsupport.h"

PG_FUNCTION_INFO_V1(ambit_key_in);
PG_FUNCTION_INFO_V1(ambit_key_out);
PG_FUNCTION_INFO_V1(ambit_query_in);
PG_FUNCTION_INFO_V1(ambit_query_out);
PG_FUNCTION_INFO_V1(ambit_make_key);
PG_FUNCTION_INFO_V1(ambit_pack_key);
PG_FUNCTION_INFO_V1(ambit_auth_query);
PG_FUNCTION_INFO_V1(ambit_key_matches_query);
PG_FUNCTION_INFO_V1(ambit_key_distance_query);
PG_FUNCTION_INFO_V1(ambit_key_matches_restrict);
PG_FUNCTION_INFO_V1(ambit_gist_consistent);
PG_FUNCTION_INFO_V1(ambit_gist_union);
PG_FUNCTION_INFO_V1(ambit_gist_compress);
PG_FUNCTION_INFO_V1(ambit_gist_penalty);
PG_FUNCTION_INFO_V1(ambit_gist_picksplit);
PG_FUNCTION_INFO_V1(ambit_gist_same);
PG_FUNCTION_INFO_V1(ambit_gist_distance);
PG_FUNCTION_INFO_V1(ambit_gist_sortsupport);

/* ============================================================================
 * SplitMix64 Ancestor Bloom Filter (4,096 bits, k = 3)
 * ============================================================================ */
static inline uint64
ambit_splitmix64(uint64 x)
{
    x += UINT64_C(0x9e3779b97f4a7c15);
    x = (x ^ (x >> 30)) * UINT64_C(0xbf58476d1ce4e5b9);
    x = (x ^ (x >> 27)) * UINT64_C(0x94d049bb133111eb);
    return x ^ (x >> 31);
}

static inline void
ambit_bloom_add(uint64 *bloom, uint64 tin)
{
    uint64 h  = ambit_splitmix64(tin);
    uint32 b0 = (uint32) (h & (AMBIT_BLOOM_BITS - 1));
    uint32 b1 = (uint32) ((h >> 12) & (AMBIT_BLOOM_BITS - 1));
    uint32 b2 = (uint32) ((h >> 24) & (AMBIT_BLOOM_BITS - 1));

    bloom[b0 >> 6] |= (UINT64_C(1) << (b0 & 63));
    bloom[b1 >> 6] |= (UINT64_C(1) << (b1 & 63));
    bloom[b2 >> 6] |= (UINT64_C(1) << (b2 & 63));
}

static inline bool
ambit_bloom_test(const uint64 *bloom, uint64 tin)
{
    uint64 h  = ambit_splitmix64(tin);
    uint32 b0 = (uint32) (h & (AMBIT_BLOOM_BITS - 1));
    uint32 b1 = (uint32) ((h >> 12) & (AMBIT_BLOOM_BITS - 1));
    uint32 b2 = (uint32) ((h >> 24) & (AMBIT_BLOOM_BITS - 1));

    return ((bloom[b0 >> 6] & (UINT64_C(1) << (b0 & 63))) != 0) &&
           ((bloom[b1 >> 6] & (UINT64_C(1) << (b1 & 63))) != 0) &&
           ((bloom[b2 >> 6] & (UINT64_C(1) << (b2 & 63))) != 0);
}

static inline int
ambit_cmp_keypair(double s1, int64 t1, double s2, int64 t2)
{
    if (s1 < s2) return -1;
    if (s1 > s2) return 1;
    if (t1 < t2) return -1;
    if (t1 > t2) return 1;
    return 0;
}

/* ============================================================================
 * Type I/O Functions
 * ============================================================================ */
Datum
ambit_key_in(PG_FUNCTION_ARGS)
{
    ereport(ERROR,
            (errcode(ERRCODE_FEATURE_NOT_SUPPORTED),
             errmsg("ambit_key values must be created via ambit.make_key()")));
    PG_RETURN_NULL();
}

Datum
ambit_key_out(PG_FUNCTION_ARGS)
{
    AmbitKeyHeader *hdr = (AmbitKeyHeader *) PG_DETOAST_DATUM(PG_GETARG_DATUM(0));
    StringInfoData  buf;

    initStringInfo(&buf);
    if (hdr->flags & AMBIT_KEY_LEAF)
    {
        AmbitKeyLeaf *leaf = (AmbitKeyLeaf *) hdr;
        appendStringInfo(&buf, "ambit_key(leaf, sort=%.6g, tie=%lld, tin=%llu, anc=%u)",
                         leaf->sort_val,
                         (long long) leaf->tie_key,
                         (unsigned long long) leaf->tin,
                         (unsigned int) leaf->n_anc);
    }
    else
    {
        AmbitKeyInternal *in = (AmbitKeyInternal *) hdr;
        appendStringInfo(&buf, "ambit_key(internal, sort=[%.6g..%.6g], tin=[%llu..%llu], sat=%u)",
                         in->min_sort, in->max_sort,
                         (unsigned long long) in->min_tin,
                         (unsigned long long) in->max_tin,
                         (unsigned int) in->bloom_saturated);
    }
    PG_RETURN_CSTRING(buf.data);
}

Datum
ambit_query_in(PG_FUNCTION_ARGS)
{
    ereport(ERROR,
            (errcode(ERRCODE_FEATURE_NOT_SUPPORTED),
             errmsg("ambit_query values must be created via ambit.auth_query()")));
    PG_RETURN_NULL();
}

Datum
ambit_query_out(PG_FUNCTION_ARGS)
{
    AmbitQuery    *q = (AmbitQuery *) PG_DETOAST_DATUM(PG_GETARG_DATUM(0));
    StringInfoData buf;

    initStringInfo(&buf);
    appendStringInfo(&buf, "ambit_query(admin=%d, desc=%d, cursor=%d, ivs=%u, scopes=%u, bloom=%d)",
                     (q->flags & AMBIT_QFLAG_IS_ADMIN) ? 1 : 0,
                     (q->flags & AMBIT_QFLAG_DESCENDING) ? 1 : 0,
                     (q->flags & AMBIT_QFLAG_HAS_CURSOR) ? 1 : 0,
                     q->n_intervals, q->n_scopes,
                     (q->flags & AMBIT_QFLAG_USE_BLOOM) ? 1 : 0);
    PG_RETURN_CSTRING(buf.data);
}

/* ============================================================================
 * Constructors: ambit.make_key & ambit.auth_query
 * ============================================================================ */
Datum
ambit_make_key(PG_FUNCTION_ARGS)
{
    double        sort_val;
    int64         tie_key;
    char         *resource_id;
    uint64        tin = 0;
    uint64        anc_tins[AMBIT_MAX_ANCESTORS];
    bool          truncated = false;
    int           n_anc;
    size_t        sz;
    AmbitKeyLeaf *leaf;

    ambit_require_admin("ambit.make_key");

    if (PG_ARGISNULL(0) || PG_ARGISNULL(1) || PG_ARGISNULL(2))
        PG_RETURN_NULL();

    sort_val = PG_GETARG_FLOAT8(0);
    if (isnan(sort_val))
        sort_val = 0.0;
    tie_key = PG_GETARG_INT64(1);
    resource_id = text_to_cstring(PG_GETARG_TEXT_PP(2));

    n_anc = ambit_get_resource_ancestors(resource_id, &tin, anc_tins,
                                         AMBIT_MAX_ANCESTORS, &truncated);
    pfree(resource_id);

    if (n_anc < 1)
    {
        anc_tins[0] = tin;
        n_anc = 1;
    }

    sz = offsetof(AmbitKeyLeaf, anc_tins) + (size_t) n_anc * sizeof(uint64);
    leaf = (AmbitKeyLeaf *) palloc0(sz);
    SET_VARSIZE(leaf, sz);
    leaf->flags = AMBIT_KEY_LEAF | (truncated ? AMBIT_KEY_ANC_TRUNCATED : 0);
    leaf->n_anc = (uint8) n_anc;
    leaf->sort_val = sort_val;
    leaf->tie_key = tie_key;
    leaf->tin = tin;
    memcpy(leaf->anc_tins, anc_tins, (size_t) n_anc * sizeof(uint64));

    PG_RETURN_POINTER(leaf);
}

/*
 * Fast zero-SPI constructor for bulk GiST population:
 * ambit_sys.pack_key(sort_val float8, tie_key int8, tin int8, anc_tins int8[])
 */
Datum
ambit_pack_key(PG_FUNCTION_ARGS)
{
    double        sort_val;
    int64         tie_key;
    uint64        tin;
    ArrayType    *arr;
    int64        *elems;
    int           nelems;
    bool          truncated = false;
    int           n_anc;
    size_t        sz;
    AmbitKeyLeaf *leaf;
    int           i;

    ambit_require_admin("ambit_sys.pack_key");

    if (PG_ARGISNULL(0) || PG_ARGISNULL(1) || PG_ARGISNULL(2) || PG_ARGISNULL(3))
        PG_RETURN_NULL();

    sort_val = PG_GETARG_FLOAT8(0);
    if (isnan(sort_val))
        sort_val = 0.0;
    tie_key = PG_GETARG_INT64(1);
    tin = (uint64) PG_GETARG_INT64(2);
    arr = PG_GETARG_ARRAYTYPE_P(3);

    if (ARR_HASNULL(arr))
        ereport(ERROR,
                (errcode(ERRCODE_NULL_VALUE_NOT_ALLOWED),
                 errmsg("ambit_sys.pack_key(): anc_tins array must not contain NULL elements")));

    if (ARR_ELEMTYPE(arr) != INT8OID)
        ereport(ERROR,
                (errcode(ERRCODE_DATATYPE_MISMATCH),
                 errmsg("ambit_sys.pack_key(): anc_tins must be bigint[]")));

    if (ARR_NDIM(arr) > 1)
        ereport(ERROR,
                (errcode(ERRCODE_ARRAY_SUBSCRIPT_ERROR),
                 errmsg("ambit_sys.pack_key(): anc_tins must be a 1-D array")));

    nelems = ArrayGetNItems(ARR_NDIM(arr), ARR_DIMS(arr));
    elems = (int64 *) ARR_DATA_PTR(arr);

    if (nelems > AMBIT_MAX_ANCESTORS)
    {
        n_anc = AMBIT_MAX_ANCESTORS;
        truncated = true;
    }
    else if (nelems < 1)
    {
        n_anc = 1;
    }
    else
    {
        n_anc = nelems;
    }

    sz = offsetof(AmbitKeyLeaf, anc_tins) + (size_t) n_anc * sizeof(uint64);
    leaf = (AmbitKeyLeaf *) palloc0(sz);
    SET_VARSIZE(leaf, sz);
    leaf->flags = AMBIT_KEY_LEAF | (truncated ? AMBIT_KEY_ANC_TRUNCATED : 0);
    leaf->n_anc = (uint8) n_anc;
    leaf->sort_val = sort_val;
    leaf->tie_key = tie_key;
    leaf->tin = tin;

    if (nelems < 1)
    {
        leaf->anc_tins[0] = tin;
    }
    else
    {
        for (i = 0; i < n_anc; i++)
            leaf->anc_tins[i] = (uint64) elems[i];
    }

    PG_RETURN_POINTER(leaf);
}

Datum
ambit_auth_query(PG_FUNCTION_ARGS)
{
    char         *perm_id;
    bool          has_cursor = false;
    double        cursor_val = 0.0;
    int64         cursor_id = 0;
    bool          descending = false;
    char          principal[AMBIT_MAX_PRINCIPAL_LEN];
    char          scope[AMBIT_MAX_PRINCIPAL_LEN];
    bool          is_admin = false;
    bool          has_scope = false;
    AmbitAuthSet  auth;
    uint32        n_scopes_pack = 0;
    size_t        sz;
    AmbitQuery   *q;

    if (PG_ARGISNULL(0))
        ereport(ERROR,
                (errcode(ERRCODE_INVALID_PARAMETER_VALUE),
                 errmsg("ambit.auth_query(): permission_id cannot be NULL")));

    perm_id = text_to_cstring(PG_GETARG_TEXT_PP(0));

    if (!PG_ARGISNULL(1))
    {
        has_cursor = true;
        cursor_val = PG_GETARG_FLOAT8(1);
        if (isnan(cursor_val))
            cursor_val = 0.0;
        cursor_id = PG_ARGISNULL(2) ? 0 : PG_GETARG_INT64(2);
    }

    if (!PG_ARGISNULL(3))
        descending = PG_GETARG_BOOL(3);

    ambit_resolve_principal(principal, sizeof(principal), &is_admin,
                            scope, sizeof(scope), &has_scope, true);

    ambit_compute_auth_set(principal, is_admin, has_scope ? scope : NULL,
                           perm_id, &auth);
    pfree(perm_id);

    if (!auth.is_admin && auth.n_scopes > 0 && auth.n_scopes <= AMBIT_MAX_BLOOM_SCOPES)
        n_scopes_pack = auth.n_scopes;

    sz = sizeof(AmbitQuery) +
         (size_t) auth.n_intervals * sizeof(AmbitInterval) +
         (size_t) n_scopes_pack * sizeof(uint64);

    q = (AmbitQuery *) palloc0(sz);
    SET_VARSIZE(q, sz);

    q->flags = 0;
    if (auth.is_admin)
        q->flags |= AMBIT_QFLAG_IS_ADMIN;
    if (has_cursor)
        q->flags |= AMBIT_QFLAG_HAS_CURSOR;
    if (descending)
        q->flags |= AMBIT_QFLAG_DESCENDING;
    if (n_scopes_pack > 0)
        q->flags |= AMBIT_QFLAG_USE_BLOOM;

    q->cursor_val = cursor_val;
    q->cursor_id = cursor_id;
    q->n_intervals = auth.n_intervals;
    q->n_scopes = n_scopes_pack;

    if (auth.n_intervals > 0)
    {
        q->min_auth_tin = auth.intervals[0].lo;
        q->max_auth_tin = auth.intervals[auth.n_intervals - 1].hi;
        memcpy(ambit_query_intervals(q), auth.intervals,
               (size_t) auth.n_intervals * sizeof(AmbitInterval));
    }
    else
    {
        q->min_auth_tin = UINT64_MAX;
        q->max_auth_tin = 0;
    }

    if (n_scopes_pack > 0)
    {
        memcpy(ambit_query_scopes(q), auth.scope_tins,
               (size_t) n_scopes_pack * sizeof(uint64));
    }

    PG_RETURN_POINTER(q);
}

/* ============================================================================
 * Direct Leaf Match & Distance Helpers (shared by SQL operators & GiST)
 * ============================================================================ */
static inline bool
ambit_leaf_consistent(const AmbitKeyLeaf *leaf, const AmbitQuery *q)
{
    if (q->flags & AMBIT_QFLAG_HAS_CURSOR)
    {
        int cmp = ambit_cmp_keypair(leaf->sort_val, leaf->tie_key,
                                    q->cursor_val, q->cursor_id);
        if (q->flags & AMBIT_QFLAG_DESCENDING)
        {
            if (cmp >= 0)
                return false;
        }
        else
        {
            if (cmp <= 0)
                return false;
        }
    }

    if (q->flags & AMBIT_QFLAG_IS_ADMIN)
        return true;

    if (q->n_intervals == 0)
        return false;

    if (leaf->tin < q->min_auth_tin || leaf->tin > q->max_auth_tin)
        return false;

    return ambit_tin_in_intervals(leaf->tin, ambit_query_intervals(q), q->n_intervals);
}

static inline bool
ambit_internal_consistent(const AmbitKeyInternal *in, const AmbitQuery *q)
{
    /* 1. Cursor bound pruning on [min_key, max_key] */
    if (q->flags & AMBIT_QFLAG_HAS_CURSOR)
    {
        if (q->flags & AMBIT_QFLAG_DESCENDING)
        {
            /* Need keys strictly < cursor; prune if min_key >= cursor */
            if (ambit_cmp_keypair(in->min_sort, in->min_tie,
                                  q->cursor_val, q->cursor_id) >= 0)
                return false;
        }
        else
        {
            /* Need keys strictly > cursor; prune if max_key <= cursor */
            if (ambit_cmp_keypair(in->max_sort, in->max_tie,
                                  q->cursor_val, q->cursor_id) <= 0)
                return false;
        }
    }

    /* 2. Admin sees everything */
    if (q->flags & AMBIT_QFLAG_IS_ADMIN)
        return true;

    /* 3. Empty grant set -> prune 100% immediately */
    if (q->n_intervals == 0)
        return false;

    /* Ablation hook: sort_only skips Euler bounding box & Bloom pruning */
    if (ambit_gist_prune_mode == AMBIT_PRUNE_SORT_ONLY)
        return true;

    /* 4. Bounding-box + binary-searched interval overlap on [min_tin, max_tin] */
    if (in->max_tin < q->min_auth_tin || in->min_tin > q->max_auth_tin)
        return false;

    if (!ambit_range_overlaps_intervals(in->min_tin, in->max_tin,
                                        ambit_query_intervals(q), q->n_intervals))
        return false;

    /* Ablation hook: euler_only skips Ancestor Bloom filter pruning */
    if (ambit_gist_prune_mode == AMBIT_PRUNE_EULER_ONLY)
        return true;

    /* 5. Hierarchical Ancestor-Only Bloom Filter pruning (0% false negatives!) */
    if ((q->flags & AMBIT_QFLAG_USE_BLOOM) && !in->bloom_saturated)
    {
        const uint64 *scopes = ambit_query_scopes(q);
        uint32        i;
        bool          any_hit = false;

        for (i = 0; i < q->n_scopes; i++)
        {
            if (ambit_bloom_test(in->bloom, scopes[i]))
            {
                any_hit = true;
                break;
            }
        }
        if (!any_hit)
            return false;
    }

    return true;
}

Datum
ambit_key_matches_query(PG_FUNCTION_ARGS)
{
    AmbitKeyHeader *hdr = (AmbitKeyHeader *) PG_DETOAST_DATUM(PG_GETARG_DATUM(0));
    AmbitQuery     *q   = (AmbitQuery *) PG_DETOAST_DATUM(PG_GETARG_DATUM(1));

    if (hdr->flags & AMBIT_KEY_LEAF)
        PG_RETURN_BOOL(ambit_leaf_consistent((const AmbitKeyLeaf *) hdr, q));
    else
        PG_RETURN_BOOL(ambit_internal_consistent((const AmbitKeyInternal *) hdr, q));
}

Datum
ambit_key_distance_query(PG_FUNCTION_ARGS)
{
    AmbitKeyHeader *hdr = (AmbitKeyHeader *) PG_DETOAST_DATUM(PG_GETARG_DATUM(0));
    AmbitQuery     *q   = (AmbitQuery *) PG_DETOAST_DATUM(PG_GETARG_DATUM(1));
    bool            desc = ((q->flags & AMBIT_QFLAG_DESCENDING) != 0);

    if (hdr->flags & AMBIT_KEY_LEAF)
    {
        const AmbitKeyLeaf *leaf = (const AmbitKeyLeaf *) hdr;
        PG_RETURN_FLOAT8(desc ? -leaf->sort_val : leaf->sort_val);
    }
    else
    {
        const AmbitKeyInternal *in = (const AmbitKeyInternal *) hdr;
        PG_RETURN_FLOAT8(desc ? -in->max_sort : in->min_sort);
    }
}

/* ============================================================================
 * GiST Union Helper (accumulates leaves or internal entries into AmbitKeyInternal)
 * ============================================================================ */
static void
ambit_internal_init_empty(AmbitKeyInternal *acc)
{
    memset(acc, 0, sizeof(AmbitKeyInternal));
    SET_VARSIZE(acc, sizeof(AmbitKeyInternal));
    acc->flags = AMBIT_KEY_INTERNAL;
    acc->bloom_saturated = 0;
    acc->min_sort = DBL_MAX;
    acc->min_tie = PG_INT64_MAX;
    acc->max_sort = -DBL_MAX;
    acc->max_tie = PG_INT64_MIN;
    acc->min_tin = UINT64_MAX;
    acc->max_tin = 0;
}

static void
ambit_internal_merge_entry(AmbitKeyInternal *acc, const AmbitKeyHeader *hdr, bool first)
{
    if (hdr->flags & AMBIT_KEY_LEAF)
    {
        const AmbitKeyLeaf *leaf = (const AmbitKeyLeaf *) hdr;
        uint8               k;

        if (first || ambit_cmp_keypair(leaf->sort_val, leaf->tie_key,
                                       acc->min_sort, acc->min_tie) < 0)
        {
            acc->min_sort = leaf->sort_val;
            acc->min_tie = leaf->tie_key;
        }
        if (first || ambit_cmp_keypair(leaf->sort_val, leaf->tie_key,
                                       acc->max_sort, acc->max_tie) > 0)
        {
            acc->max_sort = leaf->sort_val;
            acc->max_tie = leaf->tie_key;
        }
        if (first || leaf->tin < acc->min_tin)
            acc->min_tin = leaf->tin;
        if (first || leaf->tin > acc->max_tin)
            acc->max_tin = leaf->tin;

        if (leaf->flags & AMBIT_KEY_ANC_TRUNCATED)
        {
            acc->bloom_saturated = 1;
        }
        else if (!acc->bloom_saturated)
        {
            /*
             * Ancestor-Only Internal Bloom Filter: omit leaf->anc_tins[0]
             * (the leaf row's own high-cardinality tin) whenever the leaf has
             * a parent (n_anc > 1). This cuts Level-2 internal Bloom key load
             * nearly in half so Bloom pruning stays unsaturated higher up the
             * GiST tree, while ambit_compute_auth_set() maps direct-leaf grants
             * to parent_tin to guarantee 0% false negatives.
             */
            uint8 start_k = (leaf->n_anc > 1) ? 1 : 0;
            for (k = start_k; k < leaf->n_anc; k++)
                ambit_bloom_add(acc->bloom, leaf->anc_tins[k]);
        }
    }
    else
    {
        const AmbitKeyInternal *in = (const AmbitKeyInternal *) hdr;
        int                     w;

        if (first || ambit_cmp_keypair(in->min_sort, in->min_tie,
                                       acc->min_sort, acc->min_tie) < 0)
        {
            acc->min_sort = in->min_sort;
            acc->min_tie = in->min_tie;
        }
        if (first || ambit_cmp_keypair(in->max_sort, in->max_tie,
                                       acc->max_sort, acc->max_tie) > 0)
        {
            acc->max_sort = in->max_sort;
            acc->max_tie = in->max_tie;
        }
        if (first || in->min_tin < acc->min_tin)
            acc->min_tin = in->min_tin;
        if (first || in->max_tin > acc->max_tin)
            acc->max_tin = in->max_tin;

        if (in->bloom_saturated)
        {
            acc->bloom_saturated = 1;
        }
        else if (!acc->bloom_saturated)
        {
            for (w = 0; w < AMBIT_BLOOM_WORDS; w++)
                acc->bloom[w] |= in->bloom[w];
        }
    }
}

static void
ambit_internal_finalize(AmbitKeyInternal *acc)
{
    if (!acc->bloom_saturated)
    {
        uint32 bits = 0;
        int    w;

        for (w = 0; w < AMBIT_BLOOM_WORDS; w++)
            bits += (uint32) pg_popcount64(acc->bloom[w]);

        if (bits >= AMBIT_BLOOM_SATURATED)
            acc->bloom_saturated = 1;
    }
}

/* ============================================================================
 * GiST Support Functions
 * ============================================================================ */
Datum
ambit_gist_consistent(PG_FUNCTION_ARGS)
{
    GISTENTRY      *entry = (GISTENTRY *) PG_GETARG_POINTER(0);
    AmbitQuery     *q     = (AmbitQuery *) PG_DETOAST_DATUM(PG_GETARG_DATUM(1));
    StrategyNumber  strat = (StrategyNumber) PG_GETARG_UINT16(2);
    /* Oid subtype = PG_GETARG_OID(3); */
    bool           *recheck = (bool *) PG_GETARG_POINTER(4);
    AmbitKeyHeader *hdr;

    *recheck = false;

    if (DatumGetPointer(entry->key) == NULL)
        PG_RETURN_BOOL(false);

    if (strat != 1)
        elog(ERROR, "ambit_gist_consistent: unsupported strategy %u", strat);

    hdr = (AmbitKeyHeader *) PG_DETOAST_DATUM(entry->key);

    if (GIST_LEAF(entry))
        PG_RETURN_BOOL(ambit_leaf_consistent((const AmbitKeyLeaf *) hdr, q));
    else
        PG_RETURN_BOOL(ambit_internal_consistent((const AmbitKeyInternal *) hdr, q));
}

Datum
ambit_gist_union(PG_FUNCTION_ARGS)
{
    GistEntryVector  *entryvec = (GistEntryVector *) PG_GETARG_POINTER(0);
    int              *sizep    = (int *) PG_GETARG_POINTER(1);
    int               n        = entryvec->n;
    AmbitKeyInternal *out      = (AmbitKeyInternal *) palloc(sizeof(AmbitKeyInternal));
    int               i;

    ambit_internal_init_empty(out);

    for (i = 0; i < n; i++)
    {
        AmbitKeyHeader *hdr = (AmbitKeyHeader *) PG_DETOAST_DATUM(entryvec->vector[i].key);
        ambit_internal_merge_entry(out, hdr, (i == 0));
    }

    ambit_internal_finalize(out);
    *sizep = sizeof(AmbitKeyInternal);
    PG_RETURN_POINTER(out);
}

Datum
ambit_gist_compress(PG_FUNCTION_ARGS)
{
    GISTENTRY *entry = (GISTENTRY *) PG_GETARG_POINTER(0);

    if (entry->leafkey && DatumGetPointer(entry->key) != NULL)
    {
        Datum detoasted = PointerGetDatum(PG_DETOAST_DATUM(entry->key));
        if (detoasted != entry->key)
        {
            GISTENTRY *retval = (GISTENTRY *) palloc(sizeof(GISTENTRY));
            gistentryinit(*retval, detoasted, entry->rel, entry->page,
                          entry->offset, false);
            PG_RETURN_POINTER(retval);
        }
    }
    PG_RETURN_POINTER(entry);
}

static inline void
ambit_extract_bounds(const AmbitKeyHeader *hdr,
                     double *min_s, int64 *min_t,
                     double *max_s, int64 *max_t)
{
    if (hdr->flags & AMBIT_KEY_LEAF)
    {
        const AmbitKeyLeaf *leaf = (const AmbitKeyLeaf *) hdr;
        *min_s = *max_s = leaf->sort_val;
        *min_t = *max_t = leaf->tie_key;
    }
    else
    {
        const AmbitKeyInternal *in = (const AmbitKeyInternal *) hdr;
        *min_s = in->min_sort;
        *min_t = in->min_tie;
        *max_s = in->max_sort;
        *max_t = in->max_tie;
    }
}

Datum
ambit_gist_penalty(PG_FUNCTION_ARGS)
{
    GISTENTRY      *origentry = (GISTENTRY *) PG_GETARG_POINTER(0);
    GISTENTRY      *newentry  = (GISTENTRY *) PG_GETARG_POINTER(1);
    float          *result    = (float *) PG_GETARG_POINTER(2);
    AmbitKeyHeader *orig_hdr  = (AmbitKeyHeader *) PG_DETOAST_DATUM(origentry->key);
    AmbitKeyHeader *new_hdr   = (AmbitKeyHeader *) PG_DETOAST_DATUM(newentry->key);
    double          o_min_s, o_max_s, n_min_s, n_max_s;
    int64           o_min_t, o_max_t, n_min_t, n_max_t;
    double          exp_val = 0.0;

    ambit_extract_bounds(orig_hdr, &o_min_s, &o_min_t, &o_max_s, &o_max_t);
    ambit_extract_bounds(new_hdr,  &n_min_s, &n_min_t, &n_max_s, &n_max_t);

    if (n_min_s < o_min_s)
        exp_val += (o_min_s - n_min_s);
    if (n_max_s > o_max_s)
        exp_val += (n_max_s - o_max_s);

    if (exp_val == 0.0)
    {
        /* Tie-break by tie_key expansion when sort_val is already contained */
        double tie_exp = 0.0;
        if (n_min_s == o_min_s && n_min_t < o_min_t)
            tie_exp += (double) (o_min_t - n_min_t) * 1e-9;
        if (n_max_s == o_max_s && n_max_t > o_max_t)
            tie_exp += (double) (n_max_t - o_max_t) * 1e-9;
        exp_val = tie_exp;
    }

    if (exp_val > (double) FLT_MAX)
        *result = FLT_MAX;
    else
        *result = (float) exp_val;

    PG_RETURN_POINTER(result);
}

typedef struct AmbitSplitItem
{
    OffsetNumber    off;
    AmbitKeyHeader *hdr;
    double          min_sort;
    int64           min_tie;
    double          max_sort;
    int64           max_tie;
} AmbitSplitItem;

static int
cmp_split_item(const void *a, const void *b)
{
    const AmbitSplitItem *ia = (const AmbitSplitItem *) a;
    const AmbitSplitItem *ib = (const AmbitSplitItem *) b;
    int                   c;

    c = ambit_cmp_keypair(ia->min_sort, ia->min_tie, ib->min_sort, ib->min_tie);
    if (c != 0)
        return c;
    return ambit_cmp_keypair(ia->max_sort, ia->max_tie, ib->max_sort, ib->max_tie);
}

Datum
ambit_gist_picksplit(PG_FUNCTION_ARGS)
{
    GistEntryVector  *entryvec = (GistEntryVector *) PG_GETARG_POINTER(0);
    GIST_SPLITVEC    *v        = (GIST_SPLITVEC *) PG_GETARG_POINTER(1);
    OffsetNumber      maxoff   = entryvec->n - 1;
    int               nitems   = (int) maxoff;
    int               half     = nitems / 2;
    AmbitSplitItem   *items;
    AmbitKeyInternal *left_u;
    AmbitKeyInternal *right_u;
    OffsetNumber      i;
    int               idx;

    items = (AmbitSplitItem *) palloc(sizeof(AmbitSplitItem) * nitems);

    for (i = FirstOffsetNumber; i <= maxoff; i = OffsetNumberNext(i))
    {
        AmbitKeyHeader *hdr = (AmbitKeyHeader *) PG_DETOAST_DATUM(entryvec->vector[i].key);
        int             pos = (int) (i - FirstOffsetNumber);

        items[pos].off = i;
        items[pos].hdr = hdr;
        ambit_extract_bounds(hdr,
                             &items[pos].min_sort, &items[pos].min_tie,
                             &items[pos].max_sort, &items[pos].max_tie);
    }

    qsort(items, nitems, sizeof(AmbitSplitItem), cmp_split_item);

    v->spl_left = (OffsetNumber *) palloc(sizeof(OffsetNumber) * nitems);
    v->spl_right = (OffsetNumber *) palloc(sizeof(OffsetNumber) * nitems);
    v->spl_nleft = 0;
    v->spl_nright = 0;

    left_u = (AmbitKeyInternal *) palloc(sizeof(AmbitKeyInternal));
    right_u = (AmbitKeyInternal *) palloc(sizeof(AmbitKeyInternal));
    ambit_internal_init_empty(left_u);
    ambit_internal_init_empty(right_u);

    for (idx = 0; idx < nitems; idx++)
    {
        if (idx < half)
        {
            v->spl_left[v->spl_nleft++] = items[idx].off;
            ambit_internal_merge_entry(left_u, items[idx].hdr, (v->spl_nleft == 1));
        }
        else
        {
            v->spl_right[v->spl_nright++] = items[idx].off;
            ambit_internal_merge_entry(right_u, items[idx].hdr, (v->spl_nright == 1));
        }
    }

    ambit_internal_finalize(left_u);
    ambit_internal_finalize(right_u);

    v->spl_ldatum = PointerGetDatum(left_u);
    v->spl_rdatum = PointerGetDatum(right_u);

    pfree(items);
    PG_RETURN_POINTER(v);
}

Datum
ambit_gist_same(PG_FUNCTION_ARGS)
{
    AmbitKeyHeader *a      = (AmbitKeyHeader *) PG_DETOAST_DATUM(PG_GETARG_DATUM(0));
    AmbitKeyHeader *b      = (AmbitKeyHeader *) PG_DETOAST_DATUM(PG_GETARG_DATUM(1));
    bool           *result = (bool *) PG_GETARG_POINTER(2);

    if (a->flags != b->flags)
    {
        *result = false;
        PG_RETURN_POINTER(result);
    }

    if (a->flags & AMBIT_KEY_INTERNAL)
    {
        const AmbitKeyInternal *ia = (const AmbitKeyInternal *) a;
        const AmbitKeyInternal *ib = (const AmbitKeyInternal *) b;

        *result = (ia->bloom_saturated == ib->bloom_saturated &&
                   ia->min_sort == ib->min_sort &&
                   ia->min_tie == ib->min_tie &&
                   ia->max_sort == ib->max_sort &&
                   ia->max_tie == ib->max_tie &&
                   ia->min_tin == ib->min_tin &&
                   ia->max_tin == ib->max_tin &&
                   memcmp(ia->bloom, ib->bloom, sizeof(ia->bloom)) == 0);
    }
    else
    {
        const AmbitKeyLeaf *la = (const AmbitKeyLeaf *) a;
        const AmbitKeyLeaf *lb = (const AmbitKeyLeaf *) b;

        *result = (la->n_anc == lb->n_anc &&
                   la->sort_val == lb->sort_val &&
                   la->tie_key == lb->tie_key &&
                   la->tin == lb->tin &&
                   memcmp(la->anc_tins, lb->anc_tins,
                          (size_t) la->n_anc * sizeof(uint64)) == 0);
    }

    PG_RETURN_POINTER(result);
}

Datum
ambit_gist_distance(PG_FUNCTION_ARGS)
{
    GISTENTRY      *entry   = (GISTENTRY *) PG_GETARG_POINTER(0);
    AmbitQuery     *q       = (AmbitQuery *) PG_DETOAST_DATUM(PG_GETARG_DATUM(1));
    StrategyNumber  strat   = (StrategyNumber) PG_GETARG_UINT16(2);
    /* Oid subtype = PG_GETARG_OID(3); */
    bool           *recheck = (bool *) PG_GETARG_POINTER(4);
    AmbitKeyHeader *hdr;
    bool            desc;

    *recheck = false;

    if (strat != 2)
        elog(ERROR, "ambit_gist_distance: unsupported strategy %u", strat);

    hdr = (AmbitKeyHeader *) PG_DETOAST_DATUM(entry->key);
    desc = ((q->flags & AMBIT_QFLAG_DESCENDING) != 0);

    if (GIST_LEAF(entry))
    {
        const AmbitKeyLeaf *leaf = (const AmbitKeyLeaf *) hdr;
        PG_RETURN_FLOAT8(desc ? -leaf->sort_val : leaf->sort_val);
    }
    else
    {
        const AmbitKeyInternal *in = (const AmbitKeyInternal *) hdr;
        /* Exact lower bound on all leaves in this subtree */
        PG_RETURN_FLOAT8(desc ? -in->max_sort : in->min_sort);
    }
}

/* ============================================================================
 * GiST Sorted Build Support (FUNCTION 11: sortsupport)
 *
 * Orders leaf entries strictly by (sort_val, tie_key) so PostgreSQL builds
 * the GiST tree bottom-up with ~90% page fill factor, zero sort-range overlap
 * between sibling pages, and O(N log N) sequential bulk-load speed.
 * ============================================================================ */
static int
ambit_gist_sortsupport_cmp(Datum a, Datum b, SortSupport ssup)
{
    AmbitKeyHeader *ha = (AmbitKeyHeader *) PG_DETOAST_DATUM(a);
    AmbitKeyHeader *hb = (AmbitKeyHeader *) PG_DETOAST_DATUM(b);
    double          sa, sb;
    int64           ta, tb;
    int             cmp;

    if (ha->flags & AMBIT_KEY_LEAF)
    {
        sa = ((const AmbitKeyLeaf *) ha)->sort_val;
        ta = ((const AmbitKeyLeaf *) ha)->tie_key;
    }
    else
    {
        sa = ((const AmbitKeyInternal *) ha)->min_sort;
        ta = ((const AmbitKeyInternal *) ha)->min_tie;
    }

    if (hb->flags & AMBIT_KEY_LEAF)
    {
        sb = ((const AmbitKeyLeaf *) hb)->sort_val;
        tb = ((const AmbitKeyLeaf *) hb)->tie_key;
    }
    else
    {
        sb = ((const AmbitKeyInternal *) hb)->min_sort;
        tb = ((const AmbitKeyInternal *) hb)->min_tie;
    }

    cmp = ambit_cmp_keypair(sa, ta, sb, tb);

    if ((Pointer) ha != DatumGetPointer(a))
        pfree(ha);
    if ((Pointer) hb != DatumGetPointer(b))
        pfree(hb);

    return cmp;
}

Datum
ambit_gist_sortsupport(PG_FUNCTION_ARGS)
{
    SortSupport ssup = (SortSupport) PG_GETARG_POINTER(0);

    ssup->comparator = ambit_gist_sortsupport_cmp;
    ssup->ssup_extra = NULL;
    PG_RETURN_VOID();
}

/* ============================================================================
 * Planner Restriction Selectivity Estimator for public.@>(ambit_key, ambit_query)
 *
 * PostgreSQL's built-in contsel returns a hardcoded 0.001. On small tables
 * (e.g. N=10,000) or larger page sizes (e.g. N=100,000, LIMIT 200), estimating
 * N * 0.001 <= LIMIT tricks the planner into choosing a Bitmap Index Scan +
 * Sort over streaming GiST kNN, materializing and RLS-checking every matching
 * row. It also causes unnecessary BitmapAnd plans alongside selective equality
 * B-tree filters (e.g. WHERE store_id = 5000).
 *
 * When the query operand is a Const AmbitQuery we inspect its authorization
 * span; for the common STABLE ambit.auth_query(...) expression we return a
 * conservative 0.25 so streaming GiST kNN beats Bitmap+Sort for bounded LIMIT
 * queries while selective equality B-trees still win when applicable.
 * ============================================================================ */
Datum
ambit_key_matches_restrict(PG_FUNCTION_ARGS)
{
    PlannerInfo     *root = (PlannerInfo *) PG_GETARG_POINTER(0);
    /* Oid operator = PG_GETARG_OID(1); */
    List            *args = (List *) PG_GETARG_POINTER(2);
    int              varRelid = PG_GETARG_INT32(3);
    VariableStatData vardata;
    Node            *other;
    bool             varonleft;
    double           selec = 0.25;

    if (get_restriction_variable(root, args, varRelid,
                                 &vardata, &other, &varonleft))
    {
        if (varonleft && IsA(other, Const))
        {
            Const *con = (Const *) other;
            if (con->constisnull)
            {
                selec = 0.0;
            }
            else
            {
                AmbitQuery *q = (AmbitQuery *) PG_DETOAST_DATUM(con->constvalue);
                if (q->flags & AMBIT_QFLAG_IS_ADMIN)
                {
                    selec = 0.99;
                }
                else if (q->n_intervals == 0)
                {
                    selec = 0.0001;
                }
                else
                {
                    const AmbitInterval *ivs = ambit_query_intervals(q);
                    double               covered = 0.0;
                    uint32               i;

                    for (i = 0; i < q->n_intervals; i++)
                        covered += (double) (ivs[i].hi - ivs[i].lo + 1);

                    selec = covered / (double) AMBIT_MAX_TIN;
                    if (selec < 0.05)
                        selec = 0.05;
                    if (selec > 0.95)
                        selec = 0.95;
                }
                if ((Pointer) q != DatumGetPointer(con->constvalue))
                    pfree(q);
            }
        }
        ReleaseVariableStats(vardata);
    }

    CLAMP_PROBABILITY(selec);
    PG_RETURN_FLOAT8((float8) selec);
}
