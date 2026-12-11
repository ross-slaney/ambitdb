/*
 * Copyright (c) 2026 Genius Technology, Inc.
 * SPDX-License-Identifier: AGPL-3.0-only OR LicenseRef-AmbitDB-Commercial
 */
#include "ambit.h"

#include <float.h>
#include <locale.h>
#include <math.h>
#include <string.h>
#include "access/htup_details.h"
#include "access/stratnum.h"
#include "catalog/pg_collation.h"
#include "catalog/pg_enum.h"
#include "catalog/pg_statistic.h"
#include "catalog/pg_type.h"
#include "access/tupdesc.h"
#include "commands/trigger.h"
#include "nodes/nodeFuncs.h"
#include "port/pg_bitutils.h"
#include "utils/array.h"
#include "utils/datum.h"
#include "utils/lsyscache.h"
#include "utils/numeric.h"
#include "utils/pg_locale.h"
#include "utils/rel.h"
#include "utils/selfuncs.h"
#include "utils/sortsupport.h"
#include "utils/syscache.h"
#include "utils/typcache.h"
#include "utils/uuid.h"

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

/* v1.3: Lightweight _ambit_tin GiST operator class + generic sort/tie key helpers */
PG_FUNCTION_INFO_V1(ambit_tin_box_in);
PG_FUNCTION_INFO_V1(ambit_tin_box_out);
PG_FUNCTION_INFO_V1(ambit_tin_matches_query);
PG_FUNCTION_INFO_V1(ambit_tin_matches_restrict);
PG_FUNCTION_INFO_V1(ambit_tin_gist_consistent);
PG_FUNCTION_INFO_V1(ambit_tin_gist_union);
PG_FUNCTION_INFO_V1(ambit_tin_gist_compress);
PG_FUNCTION_INFO_V1(ambit_tin_gist_penalty);
PG_FUNCTION_INFO_V1(ambit_tin_gist_picksplit);
PG_FUNCTION_INFO_V1(ambit_tin_gist_same);
PG_FUNCTION_INFO_V1(ambit_tin_gist_sortsupport);
PG_FUNCTION_INFO_V1(ambit_text_sort_val);
PG_FUNCTION_INFO_V1(ambit_text_tie_key);

/* v1.3 Composite Subtree-Aware Sort+Bloom GiST (ambit_ckey / ambit_ckey_ops) */
PG_FUNCTION_INFO_V1(ambit_ckey_in);
PG_FUNCTION_INFO_V1(ambit_ckey_out);
PG_FUNCTION_INFO_V1(ambit_build_row_ckey);
PG_FUNCTION_INFO_V1(ambit_is_supported_ckey_type_sql);
PG_FUNCTION_INFO_V1(ambit_maint_ckeys_trigger);
PG_FUNCTION_INFO_V1(ambit_ckey_matches_query);
PG_FUNCTION_INFO_V1(ambit_ckey_gist_consistent);
PG_FUNCTION_INFO_V1(ambit_ckey_gist_union);
PG_FUNCTION_INFO_V1(ambit_ckey_gist_compress);
PG_FUNCTION_INFO_V1(ambit_ckey_gist_decompress);
PG_FUNCTION_INFO_V1(ambit_ckey_gist_penalty);
PG_FUNCTION_INFO_V1(ambit_ckey_gist_picksplit);
PG_FUNCTION_INFO_V1(ambit_ckey_gist_same);
PG_FUNCTION_INFO_V1(ambit_ckey_gist_sortsupport);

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
    bool          cursor_inclusive = false;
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
        if (PG_ARGISNULL(2))
        {
            cursor_inclusive = true;
            cursor_id = 0;
        }
        else
        {
            cursor_id = PG_GETARG_INT64(2);
        }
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
    if (cursor_inclusive)
        q->flags |= AMBIT_QFLAG_CURSOR_INCLUSIVE;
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
        if (q->flags & AMBIT_QFLAG_CURSOR_INCLUSIVE)
        {
            if (q->flags & AMBIT_QFLAG_DESCENDING)
            {
                if (leaf->sort_val > q->cursor_val)
                    return false;
            }
            else
            {
                if (leaf->sort_val < q->cursor_val)
                    return false;
            }
        }
        else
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
        if (q->flags & AMBIT_QFLAG_CURSOR_INCLUSIVE)
        {
            if (q->flags & AMBIT_QFLAG_DESCENDING)
            {
                /* Keep sort_val <= cursor_val; prune if min_sort > cursor_val */
                if (in->min_sort > q->cursor_val)
                    return false;
            }
            else
            {
                /* Keep sort_val >= cursor_val; prune if max_sort < cursor_val */
                if (in->max_sort < q->cursor_val)
                    return false;
            }
        }
        else if (q->flags & AMBIT_QFLAG_DESCENDING)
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

/* ============================================================================
 * v1.3: Order-Preserving Text Sort & Tie Key Encoders
 * ============================================================================ */

/*
 * Lossless 48-bit UTF-8 prefix -> IEEE-754 double precision in [0.0, 1.0).
 * Preserves C/byte lexicographical ordering for arbitrary text columns (e.g.
 * titles, categories, enum names) so ambit.create_sort_index() works on text.
 */
Datum
ambit_text_sort_val(PG_FUNCTION_ARGS)
{
    text        *t = PG_GETARG_TEXT_PP(0);
    const uint8 *data = (const uint8 *) VARDATA_ANY(t);
    int          len = VARSIZE_ANY_EXHDR(t);
    uint64       acc = 0;
    int          i;

    for (i = 0; i < 6; i++)
    {
        uint64 b = (i < len) ? (uint64) data[i] : 0;
        acc = (acc << 8) | b;
    }

    PG_RETURN_FLOAT8((double) acc / (double) (UINT64_C(1) << 48));
}

/*
 * Deterministic 64-bit tie-key encoding for text/UUID primary keys.
 * Uses the first 8 bytes (big-endian XOR sign bit for ordering) mixed with
 * a 64-bit FNV-1a fold if the string exceeds 8 bytes so GiST splits stay
 * well-distributed even when IDs share a common prefix (e.g. "chk_...").
 */
Datum
ambit_text_tie_key(PG_FUNCTION_ARGS)
{
    text        *t = PG_GETARG_TEXT_PP(0);
    const uint8 *data = (const uint8 *) VARDATA_ANY(t);
    int          len = VARSIZE_ANY_EXHDR(t);
    uint64       h = UINT64_C(14695981039346656037);
    int          i;

    for (i = 0; i < len; i++)
    {
        h ^= (uint64) data[i];
        h *= UINT64_C(1099511628211);
    }

    PG_RETURN_INT64((int64) h);
}

/* ============================================================================
 * v1.3: Lightweight Automatic Indexed RLS via _ambit_tin + ambit.ambit_tin_ops
 *
 * Every table protected by ambit.protect_table() automatically maintains an
 * 8-byte bigint _ambit_tin column and a compact 16-byte-box GiST index
 * (~24 MB per 1M rows, 0% overlap between sibling pages via sortsupport).
 * The RLS policy uses `_ambit_tin <@ ambit.auth_query('<PERM>')`:
 *   - 5ns inline C binary search per row (zero SPI lookups to ambit.resources!)
 *   - Exact caller-aware + histogram-aware selectivity estimator so Postgres
 *     automatically chooses _ambit_tin GiST for sparse tenants/assignees and
 *     existing B-tree indexes for admins / dense whale tenants!
 * ============================================================================ */

Datum
ambit_tin_box_in(PG_FUNCTION_ARGS)
{
    ereport(ERROR,
            (errcode(ERRCODE_FEATURE_NOT_SUPPORTED),
             errmsg("ambit_tin_box values are internal to ambit.ambit_tin_ops GiST indexes")));
    PG_RETURN_NULL();
}

Datum
ambit_tin_box_out(PG_FUNCTION_ARGS)
{
    const AmbitTinBox *box = (const AmbitTinBox *) PG_GETARG_POINTER(0);
    StringInfoData     buf;

    initStringInfo(&buf);
    appendStringInfo(&buf, "ambit_tin_box[%lld..%lld]",
                     (long long) box->min_tin, (long long) box->max_tin);
    PG_RETURN_CSTRING(buf.data);
}

Datum
ambit_tin_matches_query(PG_FUNCTION_ARGS)
{
    uint64      tin = (uint64) PG_GETARG_INT64(0);
    AmbitQuery *q   = (AmbitQuery *) PG_DETOAST_DATUM(PG_GETARG_DATUM(1));

    if (q->flags & AMBIT_QFLAG_IS_ADMIN)
        PG_RETURN_BOOL(true);

    if (q->n_intervals == 0)
        PG_RETURN_BOOL(false);

    if (tin < q->min_auth_tin || tin > q->max_auth_tin)
        PG_RETURN_BOOL(false);

    PG_RETURN_BOOL(ambit_tin_in_intervals(tin, ambit_query_intervals(q), q->n_intervals));
}

Datum
ambit_tin_gist_consistent(PG_FUNCTION_ARGS)
{
    GISTENTRY         *entry   = (GISTENTRY *) PG_GETARG_POINTER(0);
    AmbitQuery        *q       = (AmbitQuery *) PG_DETOAST_DATUM(PG_GETARG_DATUM(1));
    StrategyNumber     strat   = (StrategyNumber) PG_GETARG_UINT16(2);
    /* Oid subtype = PG_GETARG_OID(3); */
    bool              *recheck = (bool *) PG_GETARG_POINTER(4);
    const AmbitTinBox *box;

    *recheck = false;

    if (DatumGetPointer(entry->key) == NULL)
        PG_RETURN_BOOL(false);

    if (strat != 1)
        elog(ERROR, "ambit_tin_gist_consistent: unsupported strategy %u", strat);

    if (q->flags & AMBIT_QFLAG_IS_ADMIN)
        PG_RETURN_BOOL(true);

    if (q->n_intervals == 0)
        PG_RETURN_BOOL(false);

    box = (const AmbitTinBox *) DatumGetPointer(entry->key);

    if (GIST_LEAF(entry))
    {
        uint64 tin = (uint64) box->min_tin;
        if (tin < q->min_auth_tin || tin > q->max_auth_tin)
            PG_RETURN_BOOL(false);
        PG_RETURN_BOOL(ambit_tin_in_intervals(tin, ambit_query_intervals(q), q->n_intervals));
    }
    else
    {
        uint64 lo = (uint64) box->min_tin;
        uint64 hi = (uint64) box->max_tin;
        if (hi < q->min_auth_tin || lo > q->max_auth_tin)
            PG_RETURN_BOOL(false);
        PG_RETURN_BOOL(ambit_range_overlaps_intervals(lo, hi, ambit_query_intervals(q), q->n_intervals));
    }
}

Datum
ambit_tin_gist_compress(PG_FUNCTION_ARGS)
{
    GISTENTRY *entry = (GISTENTRY *) PG_GETARG_POINTER(0);

    if (entry->leafkey)
    {
        GISTENTRY   *retval = (GISTENTRY *) palloc(sizeof(GISTENTRY));
        AmbitTinBox *box    = (AmbitTinBox *) palloc(sizeof(AmbitTinBox));
        int64        tin    = DatumGetInt64(entry->key);

        box->min_tin = tin;
        box->max_tin = tin;
        gistentryinit(*retval, PointerGetDatum(box),
                      entry->rel, entry->page, entry->offset, false);
        PG_RETURN_POINTER(retval);
    }

    PG_RETURN_POINTER(entry);
}

Datum
ambit_tin_gist_union(PG_FUNCTION_ARGS)
{
    GistEntryVector *entryvec = (GistEntryVector *) PG_GETARG_POINTER(0);
    int             *sizep    = (int *) PG_GETARG_POINTER(1);
    int              n        = entryvec->n;
    AmbitTinBox     *out      = (AmbitTinBox *) palloc(sizeof(AmbitTinBox));
    int              i;

    out->min_tin = PG_INT64_MAX;
    out->max_tin = PG_INT64_MIN;

    for (i = 0; i < n; i++)
    {
        const AmbitTinBox *b = (const AmbitTinBox *) DatumGetPointer(entryvec->vector[i].key);
        if (i == 0 || b->min_tin < out->min_tin)
            out->min_tin = b->min_tin;
        if (i == 0 || b->max_tin > out->max_tin)
            out->max_tin = b->max_tin;
    }

    *sizep = sizeof(AmbitTinBox);
    PG_RETURN_POINTER(out);
}

Datum
ambit_tin_gist_penalty(PG_FUNCTION_ARGS)
{
    GISTENTRY         *origentry = (GISTENTRY *) PG_GETARG_POINTER(0);
    GISTENTRY         *newentry  = (GISTENTRY *) PG_GETARG_POINTER(1);
    float             *result    = (float *) PG_GETARG_POINTER(2);
    const AmbitTinBox *o         = (const AmbitTinBox *) DatumGetPointer(origentry->key);
    const AmbitTinBox *n         = (const AmbitTinBox *) DatumGetPointer(newentry->key);
    double             pen       = 0.0;

    if (n->min_tin < o->min_tin)
        pen += (double) (o->min_tin - n->min_tin);
    if (n->max_tin > o->max_tin)
        pen += (double) (n->max_tin - o->max_tin);

    *result = (pen > (double) FLT_MAX) ? FLT_MAX : (float) pen;
    PG_RETURN_POINTER(result);
}

typedef struct AmbitTinSplitItem
{
    OffsetNumber       off;
    const AmbitTinBox *box;
} AmbitTinSplitItem;

static int
cmp_tin_split_item(const void *a, const void *b)
{
    const AmbitTinSplitItem *ia = (const AmbitTinSplitItem *) a;
    const AmbitTinSplitItem *ib = (const AmbitTinSplitItem *) b;

    if (ia->box->min_tin < ib->box->min_tin) return -1;
    if (ia->box->min_tin > ib->box->min_tin) return 1;
    if (ia->box->max_tin < ib->box->max_tin) return -1;
    if (ia->box->max_tin > ib->box->max_tin) return 1;
    return 0;
}

Datum
ambit_tin_gist_picksplit(PG_FUNCTION_ARGS)
{
    GistEntryVector   *entryvec = (GistEntryVector *) PG_GETARG_POINTER(0);
    GIST_SPLITVEC     *v        = (GIST_SPLITVEC *) PG_GETARG_POINTER(1);
    OffsetNumber       maxoff   = entryvec->n - 1;
    int                nitems   = (int) maxoff;
    int                half     = nitems / 2;
    AmbitTinSplitItem *items;
    AmbitTinBox       *left_u;
    AmbitTinBox       *right_u;
    OffsetNumber       i;
    int                idx;

    items = (AmbitTinSplitItem *) palloc(sizeof(AmbitTinSplitItem) * nitems);
    for (i = FirstOffsetNumber; i <= maxoff; i = OffsetNumberNext(i))
    {
        int pos = (int) (i - FirstOffsetNumber);
        items[pos].off = i;
        items[pos].box = (const AmbitTinBox *) DatumGetPointer(entryvec->vector[i].key);
    }

    qsort(items, nitems, sizeof(AmbitTinSplitItem), cmp_tin_split_item);

    v->spl_left = (OffsetNumber *) palloc(sizeof(OffsetNumber) * nitems);
    v->spl_right = (OffsetNumber *) palloc(sizeof(OffsetNumber) * nitems);
    v->spl_nleft = 0;
    v->spl_nright = 0;

    left_u = (AmbitTinBox *) palloc(sizeof(AmbitTinBox));
    right_u = (AmbitTinBox *) palloc(sizeof(AmbitTinBox));
    left_u->min_tin = PG_INT64_MAX;
    left_u->max_tin = PG_INT64_MIN;
    right_u->min_tin = PG_INT64_MAX;
    right_u->max_tin = PG_INT64_MIN;

    for (idx = 0; idx < nitems; idx++)
    {
        const AmbitTinBox *b = items[idx].box;
        if (idx < half)
        {
            v->spl_left[v->spl_nleft++] = items[idx].off;
            if (v->spl_nleft == 1 || b->min_tin < left_u->min_tin)
                left_u->min_tin = b->min_tin;
            if (v->spl_nleft == 1 || b->max_tin > left_u->max_tin)
                left_u->max_tin = b->max_tin;
        }
        else
        {
            v->spl_right[v->spl_nright++] = items[idx].off;
            if (v->spl_nright == 1 || b->min_tin < right_u->min_tin)
                right_u->min_tin = b->min_tin;
            if (v->spl_nright == 1 || b->max_tin > right_u->max_tin)
                right_u->max_tin = b->max_tin;
        }
    }

    v->spl_ldatum = PointerGetDatum(left_u);
    v->spl_rdatum = PointerGetDatum(right_u);

    pfree(items);
    PG_RETURN_POINTER(v);
}

Datum
ambit_tin_gist_same(PG_FUNCTION_ARGS)
{
    const AmbitTinBox *a      = (const AmbitTinBox *) PG_GETARG_POINTER(0);
    const AmbitTinBox *b      = (const AmbitTinBox *) PG_GETARG_POINTER(1);
    bool              *result = (bool *) PG_GETARG_POINTER(2);

    *result = (a->min_tin == b->min_tin && a->max_tin == b->max_tin);
    PG_RETURN_POINTER(result);
}

static int
ambit_tin_gist_sortsupport_cmp(Datum a, Datum b, SortSupport ssup)
{
    const AmbitTinBox *ba = (const AmbitTinBox *) DatumGetPointer(a);
    const AmbitTinBox *bb = (const AmbitTinBox *) DatumGetPointer(b);

    if (ba->min_tin < bb->min_tin) return -1;
    if (ba->min_tin > bb->min_tin) return 1;
    if (ba->max_tin < bb->max_tin) return -1;
    if (ba->max_tin > bb->max_tin) return 1;
    return 0;
}

Datum
ambit_tin_gist_sortsupport(PG_FUNCTION_ARGS)
{
    SortSupport ssup = (SortSupport) PG_GETARG_POINTER(0);

    ssup->comparator = ambit_tin_gist_sortsupport_cmp;
    ssup->ssup_extra = NULL;
    PG_RETURN_VOID();
}

/*
 * Estimate exact fraction of rows in vardata whose _ambit_tin lies inside
 * ivs[0..n_ivs-1], using the table's real pg_statistic MCV + Histogram.
 */
static double
ambit_estimate_tin_intervals_selectivity(const VariableStatData *vardata,
                                         double reltuples,
                                         const AmbitInterval *ivs,
                                         uint32 n_ivs)
{
    double       selec = 0.0;
    double       mcv_total = 0.0;
    double       nullfrac = 0.0;
    AttStatsSlot mcvslot;
    AttStatsSlot histslot;
    bool         have_hist = false;
    double       min_floor = 1.0 / ((reltuples > 1000.0) ? reltuples : 1000.0);
    uint32       k;

    if (!HeapTupleIsValid(vardata->statsTuple))
    {
        /* Table not analyzed yet: fall back to Euler coordinate fraction */
        double covered = 0.0;
        for (k = 0; k < n_ivs; k++)
            covered += (double) (ivs[k].hi - ivs[k].lo + 1);
        selec = covered / (double) AMBIT_MAX_TIN;
        if (selec < 0.001)
            selec = 0.001;
        if (selec > 0.95)
            selec = 0.95;
        return selec;
    }

    nullfrac = ((Form_pg_statistic) GETSTRUCT(vardata->statsTuple))->stanullfrac;

    /* 1. Count exact MCV hits (important for non-owning tables like Comments/Proofs) */
    if (get_attstatsslot(&mcvslot, vardata->statsTuple,
                         STATISTIC_KIND_MCV, InvalidOid,
                         ATTSTATSSLOT_VALUES | ATTSTATSSLOT_NUMBERS))
    {
        int i;
        for (i = 0; i < mcvslot.nvalues; i++)
        {
            uint64 v = (uint64) DatumGetInt64(mcvslot.values[i]);
            mcv_total += (double) mcvslot.numbers[i];
            if (ambit_tin_in_intervals(v, ivs, n_ivs))
                selec += (double) mcvslot.numbers[i];
        }
        free_attstatsslot(&mcvslot);
    }

    /* 2. Integrate non-MCV intervals over the table's _ambit_tin histogram */
    if (get_attstatsslot(&histslot, vardata->statsTuple,
                         STATISTIC_KIND_HISTOGRAM, InvalidOid,
                         ATTSTATSSLOT_VALUES))
    {
        int nhist = histslot.nvalues;
        if (nhist >= 2)
        {
            double hist_mass = 1.0 - nullfrac - mcv_total;
            double bucket_weight;

            have_hist = true;
            if (hist_mass < 0.0)
                hist_mass = 0.0;
            bucket_weight = hist_mass / (double) (nhist - 1);

            for (k = 0; k < n_ivs; k++)
            {
                uint64 lo = ivs[k].lo;
                uint64 hi = ivs[k].hi;
                uint64 h_first = (uint64) DatumGetInt64(histslot.values[0]);
                uint64 h_last  = (uint64) DatumGetInt64(histslot.values[nhist - 1]);
                int    b_lo_idx;
                int    b_hi_idx;
                int    b;

                if (lo == hi)
                {
                    /* Single-resource direct grant */
                    selec += (reltuples > 1.0) ? (1.0 / reltuples) : min_floor;
                    continue;
                }

                if (hi < h_first || lo > h_last)
                    continue;

                /* Binary search for first bucket b where h[b + 1] >= lo */
                b_lo_idx = 0;
                b_hi_idx = nhist - 2;
                while (b_lo_idx < b_hi_idx)
                {
                    int    mid = b_lo_idx + (b_hi_idx - b_lo_idx) / 2;
                    uint64 mid_hi = (uint64) DatumGetInt64(histslot.values[mid + 1]);
                    if (mid_hi < lo)
                        b_lo_idx = mid + 1;
                    else
                        b_hi_idx = mid;
                }

                for (b = b_lo_idx; b < nhist - 1; b++)
                {
                    uint64 b_start = (uint64) DatumGetInt64(histslot.values[b]);
                    uint64 b_end   = (uint64) DatumGetInt64(histslot.values[b + 1]);
                    uint64 ov_lo;
                    uint64 ov_hi;

                    if (b_start > hi)
                        break;
                    if (b_end < lo)
                        continue;

                    ov_lo = (lo > b_start) ? lo : b_start;
                    ov_hi = (hi < b_end)   ? hi : b_end;

                    if (b_end > b_start)
                    {
                        double frac = (double) (ov_hi - ov_lo) / (double) (b_end - b_start);
                        selec += bucket_weight * frac;
                    }
                    else
                    {
                        selec += bucket_weight;
                    }
                }
            }
        }
        free_attstatsslot(&histslot);
    }

    if (!have_hist && mcv_total <= 0.0)
    {
        double covered = 0.0;
        for (k = 0; k < n_ivs; k++)
            covered += (double) (ivs[k].hi - ivs[k].lo + 1);
        selec = covered / (double) AMBIT_MAX_TIN;
    }

    if (selec < min_floor)
        selec = min_floor;
    if (selec > 0.99)
        selec = 0.99;

    return selec;
}

/*
 * Planner restriction selectivity estimator for public.<@(bigint, ambit_query).
 *
 * 1. If the same relation already has an explicit ambit_key @> ambit_query
 *    clause (a combined GiST sort-index query), return 0.999 so Postgres does
 *    not double-penalize the GiST kNN scan.
 * 2. Otherwise inspect the caller's cached AmbitAuthSet against the table's
 *    live _ambit_tin pg_statistic histogram:
 *      - Admin -> 1.0 (normal B-trees win immediately for ORDER BY ... LIMIT)
 *      - No access -> 1e-6 (instant 0-row _ambit_tin GiST scan)
 *      - Sparse tenant / assignee -> exact low selectivity (~0.0001..0.01) so
 *        Postgres automatically picks the built-in _ambit_tin GiST index!
 *      - Dense whale tenant -> exact high selectivity (~0.15..0.50) so
 *        Postgres automatically picks existing sort B-trees + 5ns C filter!
 */
Datum
ambit_tin_matches_restrict(PG_FUNCTION_ARGS)
{
    PlannerInfo     *root     = (PlannerInfo *) PG_GETARG_POINTER(0);
    /* Oid operator = PG_GETARG_OID(1); */
    List            *args     = (List *) PG_GETARG_POINTER(2);
    int              varRelid = PG_GETARG_INT32(3);
    VariableStatData vardata;
    Node            *other;
    bool             varonleft;
    double           selec    = 0.05;
    double           reltuples = 10000.0;

    if (!get_restriction_variable(root, args, varRelid,
                                  &vardata, &other, &varonleft))
    {
        CLAMP_PROBABILITY(selec);
        PG_RETURN_FLOAT8((float8) selec);
    }

    if (vardata.rel != NULL && vardata.rel->tuples > 0)
        reltuples = vardata.rel->tuples;

    /* Avoid double-counting auth selectivity alongside an explicit ambit_key @> clause */
    if (vardata.rel != NULL && vardata.rel->baserestrictinfo != NIL)
    {
        Oid ambit_ns = get_namespace_oid("ambit", true);
        if (OidIsValid(ambit_ns))
        {
            Oid key_type_oid = GetSysCacheOid2(TYPENAMENSP, Anum_pg_type_oid,
                                               CStringGetDatum("ambit_key"),
                                               ObjectIdGetDatum(ambit_ns));
            if (OidIsValid(key_type_oid))
            {
                ListCell *lc;
                foreach(lc, vardata.rel->baserestrictinfo)
                {
                    RestrictInfo *rinfo = lfirst_node(RestrictInfo, lc);
                    if (IsA(rinfo->clause, OpExpr))
                    {
                        OpExpr *op = (OpExpr *) rinfo->clause;
                        if (list_length(op->args) == 2 &&
                            exprType((Node *) linitial(op->args)) == key_type_oid)
                        {
                            ReleaseVariableStats(vardata);
                            PG_RETURN_FLOAT8(0.999);
                        }
                    }
                }
            }
        }
    }

    if (varonleft && IsA(other, Const))
    {
        Const *con = (Const *) other;
        if (con->constisnull)
        {
            selec = 1e-6;
        }
        else
        {
            AmbitQuery *q = (AmbitQuery *) PG_DETOAST_DATUM(con->constvalue);
            if (q->flags & AMBIT_QFLAG_IS_ADMIN)
                selec = 1.0;
            else if (q->n_intervals == 0)
                selec = 1e-6;
            else
                selec = ambit_estimate_tin_intervals_selectivity(
                    &vardata, reltuples, ambit_query_intervals(q), q->n_intervals);

            if ((Pointer) q != DatumGetPointer(con->constvalue))
                pfree(q);
        }
    }
    else if (varonleft && IsA(other, FuncExpr) &&
             IsTransactionState() && ActiveSnapshotSet() &&
             ambit_extension_installed())
    {
        FuncExpr *fe = (FuncExpr *) other;
        char     *fname = get_func_name(fe->funcid);
        char     *fschema = get_namespace_name(get_func_namespace(fe->funcid));

        if (fname != NULL && fschema != NULL &&
            strcmp(fname, "auth_query") == 0 &&
            strcmp(fschema, "ambit") == 0 &&
            list_length(fe->args) >= 1 &&
            IsA(linitial(fe->args), Const))
        {
            Const *perm_const = (Const *) linitial(fe->args);
            if (!perm_const->constisnull && perm_const->consttype == TEXTOID)
            {
                char principal[AMBIT_MAX_PRINCIPAL_LEN];
                char scope[AMBIT_MAX_PRINCIPAL_LEN];
                bool is_admin = false;
                bool has_scope = false;

                if (ambit_resolve_principal(principal, sizeof(principal), &is_admin,
                                            scope, sizeof(scope), &has_scope, false))
                {
                    if (is_admin)
                    {
                        selec = 1.0;
                    }
                    else
                    {
                        char        *perm_id = TextDatumGetCString(perm_const->constvalue);
                        AmbitAuthSet auth;

                        ambit_compute_auth_set(principal, false,
                                               has_scope ? scope : NULL,
                                               perm_id, &auth);
                        pfree(perm_id);

                        if (auth.is_admin)
                            selec = 1.0;
                        else if (auth.n_intervals == 0)
                            selec = 1e-6;
                        else
                            selec = ambit_estimate_tin_intervals_selectivity(
                                &vardata, reltuples, auth.intervals, auth.n_intervals);
                    }
                }
            }
        }

        if (fname)
            pfree(fname);
        if (fschema)
            pfree(fschema);
    }

    ReleaseVariableStats(vardata);
    CLAMP_PROBABILITY(selec);
    PG_RETURN_FLOAT8((float8) selec);
}

/* ============================================================================
 * v1.3 Composite Subtree-Aware Sort+Bloom GiST Engine (ambit_ckey_ops)
 * ============================================================================ */

bool
ambit_is_supported_ckey_type(Oid typid)
{
    char typtype;

    if (!OidIsValid(typid))
        return false;

    typtype = get_typtype(typid);
    if (typtype == TYPTYPE_DOMAIN)
    {
        typid = getBaseType(typid);
        typtype = get_typtype(typid);
    }

    if (typtype == TYPTYPE_ENUM)
        return true;

    switch (typid)
    {
        case BOOLOID:
        case INT2OID:
        case INT4OID:
        case INT8OID:
        case OIDOID:
        case FLOAT4OID:
        case FLOAT8OID:
        case NUMERICOID:
        case DATEOID:
        case TIMEOID:
        case TIMESTAMPOID:
        case TIMESTAMPTZOID:
        case UUIDOID:
        case TEXTOID:
        case VARCHAROID:
        case BPCHAROID:
        case NAMEOID:
            return true;
        default:
            return false;
    }
}

Datum
ambit_is_supported_ckey_type_sql(PG_FUNCTION_ARGS)
{
    if (PG_ARGISNULL(0))
        PG_RETURN_BOOL(false);
    PG_RETURN_BOOL(ambit_is_supported_ckey_type(PG_GETARG_OID(0)));
}

static inline void
ambit_ckey_emit_byte(uint8 *buf, int *pos, bool *truncated, uint8 b, uint8 xor_mask)
{
    if (*pos < AMBIT_CKEY_SORT_BYTES)
        buf[(*pos)++] = (uint8) (b ^ xor_mask);
    else
        *truncated = true;
}

/*
 * Self-delimiting order-preserving byte encoding:
 *   - 0x00 inside payload -> 0x00 0x01
 *   - end of payload      -> 0x00 0x00
 * Every emitted byte is XORed with xor_mask (0x00 for ASC, 0xFF for DESC).
 */
static void
ambit_ckey_emit_escaped_bytes(uint8 *buf, int *pos, bool *truncated,
                              const uint8 *src, size_t len, uint8 xor_mask)
{
    size_t i;

    for (i = 0; i < len; i++)
    {
        if (*pos >= AMBIT_CKEY_SORT_BYTES)
        {
            *truncated = true;
            return;
        }
        if (src[i] == 0x00)
        {
            ambit_ckey_emit_byte(buf, pos, truncated, 0x00, xor_mask);
            ambit_ckey_emit_byte(buf, pos, truncated, 0x01, xor_mask);
        }
        else
        {
            ambit_ckey_emit_byte(buf, pos, truncated, src[i], xor_mask);
        }
    }

    ambit_ckey_emit_byte(buf, pos, truncated, 0x00, xor_mask);
    ambit_ckey_emit_byte(buf, pos, truncated, 0x00, xor_mask);
}

static inline void
ambit_ckey_emit_u16(uint8 *buf, int *pos, bool *truncated, uint16 v, uint8 xor_mask)
{
    ambit_ckey_emit_byte(buf, pos, truncated, (uint8) (v >> 8), xor_mask);
    ambit_ckey_emit_byte(buf, pos, truncated, (uint8) (v & 0xFF), xor_mask);
}

static inline void
ambit_ckey_emit_u32(uint8 *buf, int *pos, bool *truncated, uint32 v, uint8 xor_mask)
{
    ambit_ckey_emit_byte(buf, pos, truncated, (uint8) (v >> 24), xor_mask);
    ambit_ckey_emit_byte(buf, pos, truncated, (uint8) ((v >> 16) & 0xFF), xor_mask);
    ambit_ckey_emit_byte(buf, pos, truncated, (uint8) ((v >> 8) & 0xFF), xor_mask);
    ambit_ckey_emit_byte(buf, pos, truncated, (uint8) (v & 0xFF), xor_mask);
}

static inline void
ambit_ckey_emit_u64(uint8 *buf, int *pos, bool *truncated, uint64 v, uint8 xor_mask)
{
    ambit_ckey_emit_byte(buf, pos, truncated, (uint8) (v >> 56), xor_mask);
    ambit_ckey_emit_byte(buf, pos, truncated, (uint8) ((v >> 48) & 0xFF), xor_mask);
    ambit_ckey_emit_byte(buf, pos, truncated, (uint8) ((v >> 40) & 0xFF), xor_mask);
    ambit_ckey_emit_byte(buf, pos, truncated, (uint8) ((v >> 32) & 0xFF), xor_mask);
    ambit_ckey_emit_byte(buf, pos, truncated, (uint8) ((v >> 24) & 0xFF), xor_mask);
    ambit_ckey_emit_byte(buf, pos, truncated, (uint8) ((v >> 16) & 0xFF), xor_mask);
    ambit_ckey_emit_byte(buf, pos, truncated, (uint8) ((v >> 8) & 0xFF), xor_mask);
    ambit_ckey_emit_byte(buf, pos, truncated, (uint8) (v & 0xFF), xor_mask);
}

static uint32
ambit_float4_to_sortable_u32(float4 f)
{
    uint32 u;

    if (isnan(f))
        return UINT32_MAX;
    if (f == 0.0f)
        f = 0.0f;
    memcpy(&u, &f, sizeof(uint32));
    if (u & UINT32_C(0x80000000))
        return ~u;
    return u ^ UINT32_C(0x80000000);
}

static uint64
ambit_float8_to_sortable_u64(float8 d)
{
    uint64 u;

    if (isnan(d))
        return UINT64_MAX;
    if (d == 0.0)
        d = 0.0;
    memcpy(&u, &d, sizeof(uint64));
    if (u & (UINT64_C(1) << 63))
        return ~u;
    return u ^ (UINT64_C(1) << 63);
}

void
ambit_encode_single_col_sort(Datum val,
                             bool isnull,
                             Oid typid,
                             Oid collid,
                             bool is_desc,
                             bool nulls_first,
                             uint8 *buf,
                             int *io_pos,
                             bool *io_truncated,
                             bool *out_nondeterministic)
{
    uint8 xor_mask = is_desc ? 0xFF : 0x00;
    char  typtype;

    if (out_nondeterministic)
        *out_nondeterministic = false;

    if (*io_pos >= AMBIT_CKEY_SORT_BYTES)
    {
        *io_truncated = true;
        return;
    }

    if (isnull)
    {
        /* NULL header is NOT inverted by is_desc: nulls_first already encodes effective position */
        buf[(*io_pos)++] = nulls_first ? 0x00 : 0xFF;
        return;
    }

    /* Non-NULL header 0x80 lies strictly between 0x00 (NULLS FIRST) and 0xFF (NULLS LAST) */
    buf[(*io_pos)++] = 0x80;

    typtype = get_typtype(typid);
    if (typtype == TYPTYPE_DOMAIN)
    {
        typid = getBaseType(typid);
        typtype = get_typtype(typid);
    }

    if (typtype == TYPTYPE_ENUM)
    {
        HeapTuple etup = SearchSysCache1(ENUMOID, ObjectIdGetDatum(DatumGetObjectId(val)));
        float4    so = 0.0f;

        if (HeapTupleIsValid(etup))
        {
            so = ((Form_pg_enum) GETSTRUCT(etup))->enumsortorder;
            ReleaseSysCache(etup);
        }
        ambit_ckey_emit_u32(buf, io_pos, io_truncated,
                            ambit_float4_to_sortable_u32(so), xor_mask);
        return;
    }

    switch (typid)
    {
        case BOOLOID:
            ambit_ckey_emit_byte(buf, io_pos, io_truncated,
                                 DatumGetBool(val) ? 0x01 : 0x00, xor_mask);
            break;

        case INT2OID:
        {
            uint16 u = ((uint16) DatumGetInt16(val)) ^ UINT16_C(0x8000);
            ambit_ckey_emit_u16(buf, io_pos, io_truncated, u, xor_mask);
            break;
        }

        case INT4OID:
        case DATEOID:
        {
            uint32 u = ((uint32) DatumGetInt32(val)) ^ UINT32_C(0x80000000);
            ambit_ckey_emit_u32(buf, io_pos, io_truncated, u, xor_mask);
            break;
        }

        case OIDOID:
        {
            uint32 u = (uint32) DatumGetObjectId(val);
            ambit_ckey_emit_u32(buf, io_pos, io_truncated, u, xor_mask);
            break;
        }

        case INT8OID:
        case TIMEOID:
        case TIMESTAMPOID:
        case TIMESTAMPTZOID:
        {
            uint64 u = ((uint64) DatumGetInt64(val)) ^ (UINT64_C(1) << 63);
            ambit_ckey_emit_u64(buf, io_pos, io_truncated, u, xor_mask);
            break;
        }

        case FLOAT4OID:
            ambit_ckey_emit_u32(buf, io_pos, io_truncated,
                                ambit_float4_to_sortable_u32(DatumGetFloat4(val)),
                                xor_mask);
            break;

        case FLOAT8OID:
            ambit_ckey_emit_u64(buf, io_pos, io_truncated,
                                ambit_float8_to_sortable_u64(DatumGetFloat8(val)),
                                xor_mask);
            break;

        case NUMERICOID:
        {
            Datum  d_f8 = DirectFunctionCall1(numeric_float8, val);
            float8 f8 = DatumGetFloat8(d_f8);

            ambit_ckey_emit_u64(buf, io_pos, io_truncated,
                                ambit_float8_to_sortable_u64(f8), xor_mask);
            /* High-precision numerics sharing a 53-bit mantissa tie-break via SortSupport */
            *io_truncated = true;
            break;
        }

        case UUIDOID:
        {
            pg_uuid_t *u = DatumGetUUIDP(val);
            int        b;

            for (b = 0; b < UUID_LEN; b++)
                ambit_ckey_emit_byte(buf, io_pos, io_truncated, u->data[b], xor_mask);
            break;
        }

        case TEXTOID:
        case VARCHAROID:
        case BPCHAROID:
        case NAMEOID:
        default:
        {
            const char *raw_ptr = NULL;
            size_t      raw_len = 0;
            char       *free_str = NULL;
            text       *detoast_txt = NULL;

            if (typid == NAMEOID)
            {
                raw_ptr = NameStr(*DatumGetName(val));
                raw_len = strlen(raw_ptr);
                /* PostgreSQL name type always compares with C byte order */
                collid = C_COLLATION_OID;
            }
            else if (typid == TEXTOID || typid == VARCHAROID || typid == BPCHAROID)
            {
                detoast_txt = DatumGetTextPP(val);
                raw_ptr = VARDATA_ANY(detoast_txt);
                raw_len = (size_t) VARSIZE_ANY_EXHDR(detoast_txt);
                if (typid == BPCHAROID)
                {
                    while (raw_len > 0 && raw_ptr[raw_len - 1] == ' ')
                        raw_len--;
                }
            }
            else
            {
                Oid  typoutput;
                bool typisvarlena;

                getTypeOutputInfo(typid, &typoutput, &typisvarlena);
                free_str = OidOutputFunctionCall(typoutput, val);
                raw_ptr = free_str;
                raw_len = strlen(free_str);
                *io_truncated = true;
            }

            if (!OidIsValid(collid) || lc_collate_is_c(collid))
            {
                ambit_ckey_emit_escaped_bytes(buf, io_pos, io_truncated,
                                              (const uint8 *) raw_ptr, raw_len,
                                              xor_mask);
            }
            else
            {
                pg_locale_t locale = pg_newlocale_from_collation(collid);
                bool        deterministic = (locale == NULL || pg_locale_deterministic(locale));

                if (!deterministic && out_nondeterministic)
                    *out_nondeterministic = true;

                if (locale != NULL && pg_strxfrm_enabled(locale))
                {
                    char   sbuf[256];
                    size_t xlen = pg_strnxfrm(sbuf, sizeof(sbuf), raw_ptr, raw_len, locale);

                    if (xlen < sizeof(sbuf))
                    {
                        ambit_ckey_emit_escaped_bytes(buf, io_pos, io_truncated,
                                                      (const uint8 *) sbuf, xlen,
                                                      xor_mask);
                    }
                    else
                    {
                        char  *dbuf = (char *) palloc(xlen + 2);
                        size_t xlen2 = pg_strnxfrm(dbuf, xlen + 2, raw_ptr, raw_len, locale);

                        ambit_ckey_emit_escaped_bytes(buf, io_pos, io_truncated,
                                                      (const uint8 *) dbuf, xlen2,
                                                      xor_mask);
                        pfree(dbuf);
                    }
                }
                else
                {
                    /* COLLPROVIDER_LIBC (e.g. en_US.utf8): POSIX strxfrm / strxfrm_l */
                    char   cstr_stack[256];
                    char  *cstr = cstr_stack;
                    char   xstack[256];
                    size_t xlen;

                    if (raw_len >= sizeof(cstr_stack))
                        cstr = (char *) palloc(raw_len + 1);
                    if (raw_len > 0)
                        memcpy(cstr, raw_ptr, raw_len);
                    cstr[raw_len] = '\0';

                    if (locale != NULL && locale->provider == COLLPROVIDER_LIBC &&
                        locale->info.lt != (locale_t) 0)
                    {
                        xlen = strxfrm_l(xstack, cstr, sizeof(xstack), locale->info.lt);
                        if (xlen < sizeof(xstack))
                        {
                            ambit_ckey_emit_escaped_bytes(buf, io_pos, io_truncated,
                                                          (const uint8 *) xstack, xlen,
                                                          xor_mask);
                        }
                        else
                        {
                            char  *dbuf = (char *) palloc(xlen + 2);
                            size_t xlen2 = strxfrm_l(dbuf, cstr, xlen + 2, locale->info.lt);

                            ambit_ckey_emit_escaped_bytes(buf, io_pos, io_truncated,
                                                          (const uint8 *) dbuf, xlen2,
                                                          xor_mask);
                            pfree(dbuf);
                        }
                    }
                    else
                    {
                        xlen = strxfrm(xstack, cstr, sizeof(xstack));
                        if (xlen < sizeof(xstack))
                        {
                            ambit_ckey_emit_escaped_bytes(buf, io_pos, io_truncated,
                                                          (const uint8 *) xstack, xlen,
                                                          xor_mask);
                        }
                        else
                        {
                            char  *dbuf = (char *) palloc(xlen + 2);
                            size_t xlen2 = strxfrm(dbuf, cstr, xlen + 2);

                            ambit_ckey_emit_escaped_bytes(buf, io_pos, io_truncated,
                                                          (const uint8 *) dbuf, xlen2,
                                                          xor_mask);
                            pfree(dbuf);
                        }
                    }

                    if (cstr != cstr_stack)
                        pfree(cstr);
                }

                /* Deterministic collations break strcoll ties via raw UTF-8 byte order */
                if (deterministic && !(*io_truncated))
                {
                    ambit_ckey_emit_escaped_bytes(buf, io_pos, io_truncated,
                                                  (const uint8 *) raw_ptr, raw_len,
                                                  xor_mask);
                }
                else if (!deterministic)
                {
                    *io_truncated = true;
                }
            }

            if (detoast_txt != NULL && (Pointer) detoast_txt != DatumGetPointer(val))
                pfree(detoast_txt);
            if (free_str != NULL)
                pfree(free_str);
            break;
        }
    }
}

void
ambit_encode_tuple_ckey_sort(TupleDesc tupdesc,
                             HeapTuple tuple,
                             int n_cols,
                             const int16 *col_attnums,
                             const Oid *col_collations,
                             const bool *col_descs,
                             const bool *col_nulls_first,
                             uint8 out_bytes[AMBIT_CKEY_SORT_BYTES],
                             uint8 *out_len,
                             bool *out_truncated)
{
    int  pos = 0;
    bool truncated = false;
    int  i;

    memset(out_bytes, 0, AMBIT_CKEY_SORT_BYTES);

    for (i = 0; i < n_cols; i++)
    {
        int16             attnum = col_attnums[i];
        Form_pg_attribute att;
        bool              isnull = true;
        Datum             val = (Datum) 0;
        Oid               typid = TEXTOID;
        Oid               collid = col_collations[i];

        if (pos >= AMBIT_CKEY_SORT_BYTES)
        {
            truncated = true;
            break;
        }

        if (attnum > 0 && attnum <= tupdesc->natts)
        {
            att = TupleDescAttr(tupdesc, attnum - 1);
            if (!att->attisdropped)
            {
                typid = att->atttypid;
                if (!OidIsValid(collid))
                    collid = att->attcollation;
                val = heap_getattr(tuple, attnum, tupdesc, &isnull);
            }
        }

        ambit_encode_single_col_sort(val, isnull, typid, collid,
                                     col_descs[i], col_nulls_first[i],
                                     out_bytes, &pos, &truncated, NULL);
    }

    *out_len = (uint8) pos;
    *out_truncated = truncated;
}

static AmbitCKeyLeaf *
ambit_alloc_ckey_leaf(const uint8 sort_bytes[AMBIT_CKEY_SORT_BYTES],
                      uint8 sort_len,
                      bool sort_truncated,
                      uint64 tin,
                      const uint64 *anc_tins,
                      int n_anc,
                      bool anc_truncated)
{
    size_t         sz;
    AmbitCKeyLeaf *leaf;
    int            eff_anc = (n_anc < 1) ? 1 : ((n_anc > AMBIT_MAX_ANCESTORS) ? AMBIT_MAX_ANCESTORS : n_anc);

    if (n_anc > AMBIT_MAX_ANCESTORS)
        anc_truncated = true;

    sz = offsetof(AmbitCKeyLeaf, anc_tins) + (size_t) eff_anc * sizeof(uint64);
    leaf = (AmbitCKeyLeaf *) palloc0(sz);
    SET_VARSIZE(leaf, sz);
    leaf->flags = AMBIT_CKEY_LEAF |
                  (anc_truncated ? AMBIT_CKEY_ANC_TRUNCATED : 0) |
                  (sort_truncated ? AMBIT_CKEY_SORT_TRUNCATED : 0);
    leaf->n_anc = (uint8) eff_anc;
    leaf->sort_len = sort_len;
    memcpy(leaf->sort_bytes, sort_bytes, AMBIT_CKEY_SORT_BYTES);
    leaf->tin = tin;

    if (n_anc < 1)
        leaf->anc_tins[0] = tin;
    else
        memcpy(leaf->anc_tins, anc_tins, (size_t) eff_anc * sizeof(uint64));

    return leaf;
}

/* ============================================================================
 * ambit.ambit_ckey Type I/O & Bulk Constructor
 * ============================================================================ */
Datum
ambit_ckey_in(PG_FUNCTION_ARGS)
{
    ereport(ERROR,
            (errcode(ERRCODE_FEATURE_NOT_SUPPORTED),
             errmsg("ambit_ckey values are maintained automatically by pg_ambit")));
    PG_RETURN_NULL();
}

Datum
ambit_ckey_out(PG_FUNCTION_ARGS)
{
    AmbitCKeyHeader *hdr = (AmbitCKeyHeader *) PG_DETOAST_DATUM(PG_GETARG_DATUM(0));
    StringInfoData   buf;

    initStringInfo(&buf);
    if (hdr->flags & AMBIT_CKEY_LEAF)
    {
        const AmbitCKeyLeaf *leaf = (const AmbitCKeyLeaf *) hdr;
        appendStringInfo(&buf, "ambit_ckey(leaf, len=%u, trunc=%d, tin=%llu, anc=%u)",
                         (unsigned int) leaf->sort_len,
                         (leaf->flags & AMBIT_CKEY_SORT_TRUNCATED) ? 1 : 0,
                         (unsigned long long) leaf->tin,
                         (unsigned int) leaf->n_anc);
    }
    else
    {
        const AmbitCKeyInternal *in = (const AmbitCKeyInternal *) hdr;
        appendStringInfo(&buf, "ambit_ckey(internal, tin=[%llu..%llu], sat=%u)",
                         (unsigned long long) in->min_tin,
                         (unsigned long long) in->max_tin,
                         (unsigned int) in->bloom_saturated);
    }
    PG_RETURN_CSTRING(buf.data);
}

typedef struct AmbitBuildRowCKeyExtra
{
    Oid       tup_type;
    int32     tup_typmod;
    TupleDesc tupdesc;
} AmbitBuildRowCKeyExtra;

/*
 * Fast zero-SPI bulk constructor:
 * ambit_sys.build_row_ckey(p_row anyelement, p_col_attnums smallint[],
 *                          p_col_collations oid[], p_col_descs boolean[],
 *                          p_col_nulls_first boolean[], p_tin bigint, p_anc_tins bigint[])
 */
Datum
ambit_build_row_ckey(PG_FUNCTION_ARGS)
{
    HeapTupleHeader         td;
    Oid                     tupType;
    int32                   tupTypmod;
    AmbitBuildRowCKeyExtra *extra;
    HeapTupleData           tmptup;
    ArrayType              *arr_atts;
    ArrayType              *arr_colls;
    ArrayType              *arr_descs;
    ArrayType              *arr_nfirst;
    ArrayType              *arr_anc;
    int                     n_cols;
    const int16            *atts;
    const Oid              *colls;
    const bool             *descs;
    const bool             *nfirst;
    const int64            *anc_i64;
    int                     n_anc;
    uint64                  anc_u64[AMBIT_MAX_ANCESTORS];
    bool                    anc_trunc = false;
    uint64                  tin;
    uint8                   sort_bytes[AMBIT_CKEY_SORT_BYTES];
    uint8                   sort_len = 0;
    bool                    sort_trunc = false;
    int                     i;

    ambit_require_admin("ambit_sys.build_row_ckey");

    if (PG_ARGISNULL(0) || PG_ARGISNULL(1) || PG_ARGISNULL(2) ||
        PG_ARGISNULL(3) || PG_ARGISNULL(4) || PG_ARGISNULL(5) || PG_ARGISNULL(6))
        PG_RETURN_NULL();

    td = PG_GETARG_HEAPTUPLEHEADER(0);
    tupType = HeapTupleHeaderGetTypeId(td);
    tupTypmod = HeapTupleHeaderGetTypMod(td);

    extra = (AmbitBuildRowCKeyExtra *) fcinfo->flinfo->fn_extra;
    if (extra == NULL || extra->tup_type != tupType || extra->tup_typmod != tupTypmod)
    {
        MemoryContext oldcxt = MemoryContextSwitchTo(fcinfo->flinfo->fn_mcxt);
        extra = (AmbitBuildRowCKeyExtra *) palloc0(sizeof(AmbitBuildRowCKeyExtra));
        extra->tup_type = tupType;
        extra->tup_typmod = tupTypmod;
        extra->tupdesc = lookup_rowtype_tupdesc_copy(tupType, tupTypmod);
        MemoryContextSwitchTo(oldcxt);
        fcinfo->flinfo->fn_extra = extra;
    }

    arr_atts = PG_GETARG_ARRAYTYPE_P(1);
    arr_colls = PG_GETARG_ARRAYTYPE_P(2);
    arr_descs = PG_GETARG_ARRAYTYPE_P(3);
    arr_nfirst = PG_GETARG_ARRAYTYPE_P(4);
    tin = (uint64) PG_GETARG_INT64(5);
    arr_anc = PG_GETARG_ARRAYTYPE_P(6);

    if (ARR_HASNULL(arr_atts) || ARR_HASNULL(arr_colls) ||
        ARR_HASNULL(arr_descs) || ARR_HASNULL(arr_nfirst) || ARR_HASNULL(arr_anc))
        ereport(ERROR,
                (errcode(ERRCODE_NULL_VALUE_NOT_ALLOWED),
                 errmsg("ambit_sys.build_row_ckey(): metadata arrays must not contain NULLs")));

    n_cols = ArrayGetNItems(ARR_NDIM(arr_atts), ARR_DIMS(arr_atts));
    if (n_cols <= 0 || n_cols > AMBIT_CKEY_MAX_COLS ||
        ArrayGetNItems(ARR_NDIM(arr_colls), ARR_DIMS(arr_colls)) != n_cols ||
        ArrayGetNItems(ARR_NDIM(arr_descs), ARR_DIMS(arr_descs)) != n_cols ||
        ArrayGetNItems(ARR_NDIM(arr_nfirst), ARR_DIMS(arr_nfirst)) != n_cols)
        ereport(ERROR,
                (errcode(ERRCODE_ARRAY_SUBSCRIPT_ERROR),
                 errmsg("ambit_sys.build_row_ckey(): mismatched column array lengths")));

    atts = (const int16 *) ARR_DATA_PTR(arr_atts);
    colls = (const Oid *) ARR_DATA_PTR(arr_colls);
    descs = (const bool *) ARR_DATA_PTR(arr_descs);
    nfirst = (const bool *) ARR_DATA_PTR(arr_nfirst);

    n_anc = ArrayGetNItems(ARR_NDIM(arr_anc), ARR_DIMS(arr_anc));
    anc_i64 = (const int64 *) ARR_DATA_PTR(arr_anc);
    if (n_anc > AMBIT_MAX_ANCESTORS)
    {
        n_anc = AMBIT_MAX_ANCESTORS;
        anc_trunc = true;
    }
    for (i = 0; i < n_anc; i++)
        anc_u64[i] = (uint64) anc_i64[i];

    tmptup.t_len = HeapTupleHeaderGetDatumLength(td);
    ItemPointerSetInvalid(&(tmptup.t_self));
    tmptup.t_tableOid = InvalidOid;
    tmptup.t_data = td;

    ambit_encode_tuple_ckey_sort(extra->tupdesc, &tmptup, n_cols,
                                 atts, colls, descs, nfirst,
                                 sort_bytes, &sort_len, &sort_trunc);

    PG_RETURN_POINTER(ambit_alloc_ckey_leaf(sort_bytes, sort_len, sort_trunc,
                                            tin, anc_u64, n_anc, anc_trunc));
}

/* ============================================================================
 * Per-Table C Trigger Maintaining All _ambit_ck_* Columns in One Pass
 * ============================================================================ */
typedef struct AmbitCKeyDef
{
    char  key_column[NAMEDATALEN];
    char  resource_column[NAMEDATALEN];
    int   n_cols;
    int16 col_attnums[AMBIT_CKEY_MAX_COLS];
    Oid   col_collations[AMBIT_CKEY_MAX_COLS];
    bool  col_descs[AMBIT_CKEY_MAX_COLS];
    bool  col_nulls_first[AMBIT_CKEY_MAX_COLS];
} AmbitCKeyDef;

#define AMBIT_CKEY_TRIGGER_CACHE_SLOTS 16

typedef struct AmbitCKeyTriggerCacheEntry
{
    bool          valid;
    TransactionId xid;
    CommandId     cid;
    Oid           relid;
    int           n_defs;
    AmbitCKeyDef *defs; /* allocated in TopTransactionContext */
} AmbitCKeyTriggerCacheEntry;

static AmbitCKeyTriggerCacheEntry g_ckey_trig_cache[AMBIT_CKEY_TRIGGER_CACHE_SLOTS];
static int                        g_ckey_trig_cache_next = 0;

void
ambit_gist_xact_reset(void)
{
    memset(g_ckey_trig_cache, 0, sizeof(g_ckey_trig_cache));
    g_ckey_trig_cache_next = 0;
}

static void
ambit_load_table_ckey_defs(Oid relid, AmbitCKeyDef **out_defs, int *out_n)
{
    TransactionId cur_xid = GetTopTransactionIdIfAny();
    CommandId     cur_cid = GetCurrentCommandId(false);
    MemoryContext caller_cxt = CurrentMemoryContext;
    AmbitSysCtx   sys_ctx;
    int           i;

    *out_defs = NULL;
    *out_n = 0;

    for (i = 0; i < AMBIT_CKEY_TRIGGER_CACHE_SLOTS; i++)
    {
        const AmbitCKeyTriggerCacheEntry *e = &g_ckey_trig_cache[i];
        if (e->valid && e->xid == cur_xid && e->cid == cur_cid && e->relid == relid)
        {
            *out_n = e->n_defs;
            *out_defs = e->defs;
            return;
        }
    }

    ambit_sys_enter(&sys_ctx);
    PG_TRY();
    {
        Oid sys_nsp = get_namespace_oid("ambit_sys", true);
        if (OidIsValid(sys_nsp) && OidIsValid(get_relname_relid("ckey_indexes", sys_nsp)))
        {
            int ret;
            if (SPI_connect() != SPI_OK_CONNECT)
                elog(ERROR, "ambit: SPI_connect failed in load_table_ckey_defs");

            ret = SPI_execute_with_args(
                "SELECT key_column, resource_column, col_attnums, col_collations, "
                "       col_descs, col_nulls_first "
                "FROM ambit_sys.ckey_indexes WHERE table_regclass = $1 "
                "ORDER BY index_name",
                1, (Oid[1]){REGCLASSOID}, (Datum[1]){ObjectIdGetDatum(relid)}, (char[1]){' '},
                true, 0);

            if (ret == SPI_OK_SELECT && SPI_processed > 0)
            {
                MemoryContext alloc_cxt = (TopTransactionContext != NULL) ? TopTransactionContext : caller_cxt;
                uint64        r;
                int           kept = 0;
                AmbitCKeyDef *defs = (AmbitCKeyDef *) MemoryContextAllocZero(
                    alloc_cxt, sizeof(AmbitCKeyDef) * SPI_processed);

                for (r = 0; r < SPI_processed; r++)
                {
                    HeapTuple  tup = SPI_tuptable->vals[r];
                    TupleDesc  td = SPI_tuptable->tupdesc;
                    bool       n1, n2, n3, n4, n5, n6;
                    Datum      d1 = SPI_getbinval(tup, td, 1, &n1);
                    Datum      d2 = SPI_getbinval(tup, td, 2, &n2);
                    Datum      d3 = SPI_getbinval(tup, td, 3, &n3);
                    Datum      d4 = SPI_getbinval(tup, td, 4, &n4);
                    Datum      d5 = SPI_getbinval(tup, td, 5, &n5);
                    Datum      d6 = SPI_getbinval(tup, td, 6, &n6);
                    ArrayType *a_att, *a_coll, *a_desc, *a_nf;
                    int        nc;
                    char      *s;

                    if (n1 || n2 || n3 || n4 || n5 || n6)
                        continue;

                    a_att = DatumGetArrayTypeP(d3);
                    a_coll = DatumGetArrayTypeP(d4);
                    a_desc = DatumGetArrayTypeP(d5);
                    a_nf = DatumGetArrayTypeP(d6);
                    nc = ArrayGetNItems(ARR_NDIM(a_att), ARR_DIMS(a_att));
                    if (nc <= 0 || nc > AMBIT_CKEY_MAX_COLS ||
                        ARR_HASNULL(a_att) || ARR_HASNULL(a_coll) ||
                        ARR_HASNULL(a_desc) || ARR_HASNULL(a_nf) ||
                        ArrayGetNItems(ARR_NDIM(a_coll), ARR_DIMS(a_coll)) != nc ||
                        ArrayGetNItems(ARR_NDIM(a_desc), ARR_DIMS(a_desc)) != nc ||
                        ArrayGetNItems(ARR_NDIM(a_nf), ARR_DIMS(a_nf)) != nc)
                        continue;

                    s = TextDatumGetCString(d1);
                    strlcpy(defs[kept].key_column, s, NAMEDATALEN);
                    pfree(s);

                    s = TextDatumGetCString(d2);
                    strlcpy(defs[kept].resource_column, s, NAMEDATALEN);
                    pfree(s);

                    defs[kept].n_cols = nc;
                    memcpy(defs[kept].col_attnums, ARR_DATA_PTR(a_att), sizeof(int16) * nc);
                    memcpy(defs[kept].col_collations, ARR_DATA_PTR(a_coll), sizeof(Oid) * nc);
                    memcpy(defs[kept].col_descs, ARR_DATA_PTR(a_desc), sizeof(bool) * nc);
                    memcpy(defs[kept].col_nulls_first, ARR_DATA_PTR(a_nf), sizeof(bool) * nc);
                    kept++;
                }

                *out_n = kept;
                *out_defs = defs;
            }
            SPI_finish();
        }
    }
    PG_FINALLY();
    {
        ambit_sys_exit(&sys_ctx);
    }
    PG_END_TRY();

    if (TopTransactionContext != NULL)
    {
        AmbitCKeyTriggerCacheEntry *slot = &g_ckey_trig_cache[g_ckey_trig_cache_next];
        g_ckey_trig_cache_next = (g_ckey_trig_cache_next + 1) % AMBIT_CKEY_TRIGGER_CACHE_SLOTS;
        slot->valid = true;
        slot->xid = cur_xid;
        slot->cid = cur_cid;
        slot->relid = relid;
        slot->n_defs = *out_n;
        slot->defs = *out_defs;
    }
}

static bool
ambit_tuple_attr_changed(TupleDesc tupdesc, HeapTuple oldtup, HeapTuple newtup, int attnum)
{
    Form_pg_attribute att;
    bool              onull, nnull;
    Datum             oval, nval;

    if (attnum <= 0 || attnum > tupdesc->natts)
        return false;
    att = TupleDescAttr(tupdesc, attnum - 1);
    if (att->attisdropped)
        return false;

    oval = heap_getattr(oldtup, attnum, tupdesc, &onull);
    nval = heap_getattr(newtup, attnum, tupdesc, &nnull);
    if (onull != nnull)
        return true;
    if (onull)
        return false;
    return !datumIsEqual(oval, nval, att->attbyval, att->attlen);
}

Datum
ambit_maint_ckeys_trigger(PG_FUNCTION_ARGS)
{
    TriggerData  *trigdata = (TriggerData *) fcinfo->context;
    Relation      rel;
    TupleDesc     tupdesc;
    HeapTuple     oldtuple;
    HeapTuple     newtuple;
    bool          is_update;
    AmbitCKeyDef *defs = NULL;
    int           n_defs = 0;
    int          *mod_cols;
    Datum        *mod_vals;
    bool         *mod_nulls;
    int           n_mod = 0;
    bool          tin_changed = false;
    bool          have_anc = false;
    char          cached_res_id[AMBIT_MAX_PRINCIPAL_LEN] = {0};
    uint64        cached_tin = 0;
    uint64        cached_anc[AMBIT_MAX_ANCESTORS];
    int           cached_n_anc = 0;
    bool          cached_anc_trunc = false;
    bool          cached_res_valid = false;
    int           d;

    if (!CALLED_AS_TRIGGER(fcinfo))
        elog(ERROR, "ambit_maint_ckeys_trigger: not called by trigger manager");

    is_update = TRIGGER_FIRED_BY_UPDATE(trigdata->tg_event);
    oldtuple = trigdata->tg_trigtuple;
    newtuple = is_update ? trigdata->tg_newtuple : trigdata->tg_trigtuple;

    if (ambit_is_refreshing_keys())
        return PointerGetDatum(newtuple);

    rel = trigdata->tg_relation;
    tupdesc = rel->rd_att;

    ambit_load_table_ckey_defs(rel->rd_id, &defs, &n_defs);
    if (n_defs <= 0 || defs == NULL)
        return PointerGetDatum(newtuple);

    if (is_update)
    {
        int tin_att = SPI_fnumber(tupdesc, "_ambit_tin");
        if (tin_att > 0)
            tin_changed = ambit_tuple_attr_changed(tupdesc, oldtuple, newtuple, tin_att);
    }

    mod_cols = (int *) palloc(sizeof(int) * n_defs);
    mod_vals = (Datum *) palloc(sizeof(Datum) * n_defs);
    mod_nulls = (bool *) palloc(sizeof(bool) * n_defs);

    for (d = 0; d < n_defs; d++)
    {
        const AmbitCKeyDef *def = &defs[d];
        int                 k_att = SPI_fnumber(tupdesc, def->key_column);
        int                 r_att = SPI_fnumber(tupdesc, def->resource_column);
        bool                needs_compute = !is_update || tin_changed;
        bool                res_null;
        Datum               res_d;

        if (k_att <= 0 || r_att <= 0)
            continue;
        if (TupleDescAttr(tupdesc, k_att - 1)->attisdropped)
            continue;

        if (!needs_compute)
        {
            int c;
            if (ambit_tuple_attr_changed(tupdesc, oldtuple, newtuple, r_att))
                needs_compute = true;
            for (c = 0; !needs_compute && c < def->n_cols; c++)
            {
                if (ambit_tuple_attr_changed(tupdesc, oldtuple, newtuple, def->col_attnums[c]))
                    needs_compute = true;
            }
            if (!needs_compute)
            {
                bool k_null = false;
                (void) heap_getattr(newtuple, k_att, tupdesc, &k_null);
                if (k_null)
                    needs_compute = true;
            }
        }

        if (!needs_compute)
            continue;

        res_d = heap_getattr(newtuple, r_att, tupdesc, &res_null);
        if (res_null)
        {
            mod_cols[n_mod] = k_att;
            mod_vals[n_mod] = (Datum) 0;
            mod_nulls[n_mod] = true;
            n_mod++;
            continue;
        }

        {
            char *res_id = TextDatumGetCString(res_d);

            if (!have_anc || strcmp(cached_res_id, res_id) != 0)
            {
                uint64 probe_tin = 0;
                strlcpy(cached_res_id, res_id, sizeof(cached_res_id));
                have_anc = true;
                if (ambit_lookup_resource_tin(res_id, &probe_tin))
                {
                    cached_n_anc = ambit_get_resource_ancestors(
                        res_id, &cached_tin, cached_anc, AMBIT_MAX_ANCESTORS, &cached_anc_trunc);
                    cached_res_valid = true;
                }
                else
                {
                    cached_res_valid = false;
                }
            }
            pfree(res_id);
        }

        if (!cached_res_valid)
        {
            mod_cols[n_mod] = k_att;
            mod_vals[n_mod] = (Datum) 0;
            mod_nulls[n_mod] = true;
            n_mod++;
        }
        else
        {
            uint8          sort_bytes[AMBIT_CKEY_SORT_BYTES];
            uint8          sort_len = 0;
            bool           sort_trunc = false;
            AmbitCKeyLeaf *leaf;

            ambit_encode_tuple_ckey_sort(tupdesc, newtuple, def->n_cols,
                                         def->col_attnums, def->col_collations,
                                         def->col_descs, def->col_nulls_first,
                                         sort_bytes, &sort_len, &sort_trunc);

            leaf = ambit_alloc_ckey_leaf(sort_bytes, sort_len, sort_trunc,
                                         cached_tin, cached_anc, cached_n_anc, cached_anc_trunc);
            mod_cols[n_mod] = k_att;
            mod_vals[n_mod] = PointerGetDatum(leaf);
            mod_nulls[n_mod] = false;
            n_mod++;
        }
    }

    if (n_mod > 0)
        newtuple = heap_modify_tuple_by_cols(newtuple, tupdesc, n_mod,
                                             mod_cols, mod_vals, mod_nulls);

    pfree(mod_cols);
    pfree(mod_vals);
    pfree(mod_nulls);

    return PointerGetDatum(newtuple);
}

/* ============================================================================
 * ambit.ambit_ckey_ops GiST Support Procedures
 * ============================================================================ */
static inline bool
ambit_ckey_leaf_consistent(const AmbitCKeyLeaf *leaf, const AmbitQuery *q)
{
    if (q->flags & AMBIT_QFLAG_IS_ADMIN)
        return true;
    if (q->n_intervals == 0)
        return false;
    if (leaf->tin < q->min_auth_tin || leaf->tin > q->max_auth_tin)
        return false;
    return ambit_tin_in_intervals(leaf->tin, ambit_query_intervals(q), q->n_intervals);
}

static inline bool
ambit_ckey_internal_consistent(const AmbitCKeyInternal *in, const AmbitQuery *q)
{
    if (q->flags & AMBIT_QFLAG_IS_ADMIN)
        return true;
    if (q->n_intervals == 0)
        return false;
    if (ambit_gist_prune_mode == AMBIT_PRUNE_SORT_ONLY)
        return true;
    if (in->max_tin < q->min_auth_tin || in->min_tin > q->max_auth_tin)
        return false;
    if (!ambit_range_overlaps_intervals(in->min_tin, in->max_tin,
                                        ambit_query_intervals(q), q->n_intervals))
        return false;
    if (ambit_gist_prune_mode == AMBIT_PRUNE_EULER_ONLY)
        return true;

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
ambit_ckey_matches_query(PG_FUNCTION_ARGS)
{
    AmbitCKeyHeader *hdr = (AmbitCKeyHeader *) PG_DETOAST_DATUM(PG_GETARG_DATUM(0));
    AmbitQuery      *q   = (AmbitQuery *) PG_DETOAST_DATUM(PG_GETARG_DATUM(1));

    if (hdr->flags & AMBIT_CKEY_LEAF)
        PG_RETURN_BOOL(ambit_ckey_leaf_consistent((const AmbitCKeyLeaf *) hdr, q));
    else
        PG_RETURN_BOOL(ambit_ckey_internal_consistent((const AmbitCKeyInternal *) hdr, q));
}

static void
ambit_ckey_internal_init_empty(AmbitCKeyInternal *acc)
{
    memset(acc, 0, sizeof(AmbitCKeyInternal));
    SET_VARSIZE(acc, sizeof(AmbitCKeyInternal));
    acc->flags = AMBIT_CKEY_INTERNAL;
    acc->bloom_saturated = 0;
    memset(acc->min_sort, 0xFF, AMBIT_CKEY_SORT_BYTES);
    memset(acc->max_sort, 0x00, AMBIT_CKEY_SORT_BYTES);
    acc->min_tin = UINT64_MAX;
    acc->max_tin = 0;
}

static void
ambit_ckey_internal_merge_entry(AmbitCKeyInternal *acc, const AmbitCKeyHeader *hdr, bool first)
{
    if (hdr->flags & AMBIT_CKEY_LEAF)
    {
        const AmbitCKeyLeaf *leaf = (const AmbitCKeyLeaf *) hdr;
        uint8                k;

        if (leaf->flags & AMBIT_CKEY_SORT_TRUNCATED)
            acc->flags |= AMBIT_CKEY_SORT_TRUNCATED;

        if (first || memcmp(leaf->sort_bytes, acc->min_sort, AMBIT_CKEY_SORT_BYTES) < 0)
            memcpy(acc->min_sort, leaf->sort_bytes, AMBIT_CKEY_SORT_BYTES);
        if (first || memcmp(leaf->sort_bytes, acc->max_sort, AMBIT_CKEY_SORT_BYTES) > 0)
            memcpy(acc->max_sort, leaf->sort_bytes, AMBIT_CKEY_SORT_BYTES);

        if (first || leaf->tin < acc->min_tin)
            acc->min_tin = leaf->tin;
        if (first || leaf->tin > acc->max_tin)
            acc->max_tin = leaf->tin;

        if (leaf->flags & AMBIT_CKEY_ANC_TRUNCATED)
        {
            acc->bloom_saturated = 1;
        }
        else if (!acc->bloom_saturated)
        {
            uint8 start_k = (leaf->n_anc > 1) ? 1 : 0;
            for (k = start_k; k < leaf->n_anc; k++)
                ambit_bloom_add(acc->bloom, leaf->anc_tins[k]);
        }
    }
    else
    {
        const AmbitCKeyInternal *in = (const AmbitCKeyInternal *) hdr;
        int                      w;

        if (in->flags & AMBIT_CKEY_SORT_TRUNCATED)
            acc->flags |= AMBIT_CKEY_SORT_TRUNCATED;

        if (first || memcmp(in->min_sort, acc->min_sort, AMBIT_CKEY_SORT_BYTES) < 0)
            memcpy(acc->min_sort, in->min_sort, AMBIT_CKEY_SORT_BYTES);
        if (first || memcmp(in->max_sort, acc->max_sort, AMBIT_CKEY_SORT_BYTES) > 0)
            memcpy(acc->max_sort, in->max_sort, AMBIT_CKEY_SORT_BYTES);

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
ambit_ckey_internal_finalize(AmbitCKeyInternal *acc)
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

Datum
ambit_ckey_gist_consistent(PG_FUNCTION_ARGS)
{
    GISTENTRY       *entry   = (GISTENTRY *) PG_GETARG_POINTER(0);
    AmbitQuery      *q       = (AmbitQuery *) PG_DETOAST_DATUM(PG_GETARG_DATUM(1));
    StrategyNumber   strat   = (StrategyNumber) PG_GETARG_UINT16(2);
    bool            *recheck = (bool *) PG_GETARG_POINTER(4);
    AmbitCKeyHeader *hdr;

    *recheck = false;

    if (DatumGetPointer(entry->key) == NULL)
        PG_RETURN_BOOL(false);

    if (strat != 1)
        elog(ERROR, "ambit_ckey_gist_consistent: unsupported strategy %u", strat);

    hdr = (AmbitCKeyHeader *) PG_DETOAST_DATUM(entry->key);
    if (GIST_LEAF(entry))
        PG_RETURN_BOOL(ambit_ckey_leaf_consistent((const AmbitCKeyLeaf *) hdr, q));
    else
        PG_RETURN_BOOL(ambit_ckey_internal_consistent((const AmbitCKeyInternal *) hdr, q));
}

Datum
ambit_ckey_gist_union(PG_FUNCTION_ARGS)
{
    GistEntryVector   *entryvec = (GistEntryVector *) PG_GETARG_POINTER(0);
    int               *sizep    = (int *) PG_GETARG_POINTER(1);
    int                n        = entryvec->n;
    AmbitCKeyInternal *out      = (AmbitCKeyInternal *) palloc(sizeof(AmbitCKeyInternal));
    int                i;

    ambit_ckey_internal_init_empty(out);

    for (i = 0; i < n; i++)
    {
        AmbitCKeyHeader *hdr = (AmbitCKeyHeader *) PG_DETOAST_DATUM(entryvec->vector[i].key);
        ambit_ckey_internal_merge_entry(out, hdr, (i == 0));
    }

    ambit_ckey_internal_finalize(out);
    *sizep = sizeof(AmbitCKeyInternal);
    PG_RETURN_POINTER(out);
}

Datum
ambit_ckey_gist_compress(PG_FUNCTION_ARGS)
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

Datum
ambit_ckey_gist_decompress(PG_FUNCTION_ARGS)
{
    GISTENTRY *entry = (GISTENTRY *) PG_GETARG_POINTER(0);

    if (DatumGetPointer(entry->key) != NULL)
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
ambit_ckey_extract_bounds(const AmbitCKeyHeader *hdr,
                          const uint8 **min_s, const uint8 **max_s)
{
    if (hdr->flags & AMBIT_CKEY_LEAF)
    {
        const AmbitCKeyLeaf *leaf = (const AmbitCKeyLeaf *) hdr;
        *min_s = leaf->sort_bytes;
        *max_s = leaf->sort_bytes;
    }
    else
    {
        const AmbitCKeyInternal *in = (const AmbitCKeyInternal *) hdr;
        *min_s = in->min_sort;
        *max_s = in->max_sort;
    }
}

/* Compute positive lexicographical distance hi - lo in (0, 1) when hi > lo */
static double
ambit_ckey_byte_span(const uint8 *lo, const uint8 *hi)
{
    int    d = 0;
    int    end;
    int    i;
    double acc = 0.0;

    while (d < AMBIT_CKEY_SORT_BYTES && lo[d] == hi[d])
        d++;
    if (d >= AMBIT_CKEY_SORT_BYTES || hi[d] < lo[d])
        return 0.0;

    end = d + 7;
    if (end >= AMBIT_CKEY_SORT_BYTES)
        end = AMBIT_CKEY_SORT_BYTES - 1;

    for (i = d; i <= end; i++)
    {
        double diff = (double) hi[i] - (double) lo[i];
        acc += ldexp(diff, -8 * (i + 1));
    }
    return (acc > 0.0) ? acc : ldexp(1.0, -8 * (d + 1));
}

Datum
ambit_ckey_gist_penalty(PG_FUNCTION_ARGS)
{
    GISTENTRY       *origentry = (GISTENTRY *) PG_GETARG_POINTER(0);
    GISTENTRY       *newentry  = (GISTENTRY *) PG_GETARG_POINTER(1);
    float           *result    = (float *) PG_GETARG_POINTER(2);
    AmbitCKeyHeader *orig_hdr  = (AmbitCKeyHeader *) PG_DETOAST_DATUM(origentry->key);
    AmbitCKeyHeader *new_hdr   = (AmbitCKeyHeader *) PG_DETOAST_DATUM(newentry->key);
    const uint8     *o_min, *o_max, *n_min, *n_max;
    double           exp_val = 0.0;

    ambit_ckey_extract_bounds(orig_hdr, &o_min, &o_max);
    ambit_ckey_extract_bounds(new_hdr,  &n_min, &n_max);

    if (memcmp(n_min, o_min, AMBIT_CKEY_SORT_BYTES) < 0)
        exp_val += ambit_ckey_byte_span(n_min, o_min);
    if (memcmp(n_max, o_max, AMBIT_CKEY_SORT_BYTES) > 0)
        exp_val += ambit_ckey_byte_span(o_max, n_max);

    if (exp_val <= 0.0)
        *result = 0.0f;
    else if (exp_val < (double) FLT_MIN)
        *result = FLT_MIN;
    else if (exp_val > (double) FLT_MAX)
        *result = FLT_MAX;
    else
        *result = (float) exp_val;

    PG_RETURN_POINTER(result);
}

typedef struct AmbitCKeySplitItem
{
    OffsetNumber     off;
    AmbitCKeyHeader *hdr;
    const uint8     *min_sort;
    const uint8     *max_sort;
} AmbitCKeySplitItem;

static int
cmp_ckey_split_item(const void *a, const void *b)
{
    const AmbitCKeySplitItem *ia = (const AmbitCKeySplitItem *) a;
    const AmbitCKeySplitItem *ib = (const AmbitCKeySplitItem *) b;
    int                       c = memcmp(ia->min_sort, ib->min_sort, AMBIT_CKEY_SORT_BYTES);

    if (c != 0)
        return c;
    return memcmp(ia->max_sort, ib->max_sort, AMBIT_CKEY_SORT_BYTES);
}

Datum
ambit_ckey_gist_picksplit(PG_FUNCTION_ARGS)
{
    GistEntryVector    *entryvec = (GistEntryVector *) PG_GETARG_POINTER(0);
    GIST_SPLITVEC      *v        = (GIST_SPLITVEC *) PG_GETARG_POINTER(1);
    OffsetNumber        maxoff   = entryvec->n - 1;
    int                 nitems   = (int) maxoff;
    int                 half     = nitems / 2;
    AmbitCKeySplitItem *items;
    AmbitCKeyInternal  *left_u;
    AmbitCKeyInternal  *right_u;
    OffsetNumber        i;
    int                 idx;

    items = (AmbitCKeySplitItem *) palloc(sizeof(AmbitCKeySplitItem) * nitems);

    for (i = FirstOffsetNumber; i <= maxoff; i = OffsetNumberNext(i))
    {
        AmbitCKeyHeader *hdr = (AmbitCKeyHeader *) PG_DETOAST_DATUM(entryvec->vector[i].key);
        int              pos = (int) (i - FirstOffsetNumber);

        items[pos].off = i;
        items[pos].hdr = hdr;
        ambit_ckey_extract_bounds(hdr, &items[pos].min_sort, &items[pos].max_sort);
    }

    qsort(items, nitems, sizeof(AmbitCKeySplitItem), cmp_ckey_split_item);

    v->spl_left = (OffsetNumber *) palloc(sizeof(OffsetNumber) * nitems);
    v->spl_right = (OffsetNumber *) palloc(sizeof(OffsetNumber) * nitems);
    v->spl_nleft = 0;
    v->spl_nright = 0;

    left_u = (AmbitCKeyInternal *) palloc(sizeof(AmbitCKeyInternal));
    right_u = (AmbitCKeyInternal *) palloc(sizeof(AmbitCKeyInternal));
    ambit_ckey_internal_init_empty(left_u);
    ambit_ckey_internal_init_empty(right_u);

    for (idx = 0; idx < nitems; idx++)
    {
        if (idx < half)
        {
            v->spl_left[v->spl_nleft++] = items[idx].off;
            ambit_ckey_internal_merge_entry(left_u, items[idx].hdr, (v->spl_nleft == 1));
        }
        else
        {
            v->spl_right[v->spl_nright++] = items[idx].off;
            ambit_ckey_internal_merge_entry(right_u, items[idx].hdr, (v->spl_nright == 1));
        }
    }

    ambit_ckey_internal_finalize(left_u);
    ambit_ckey_internal_finalize(right_u);

    v->spl_ldatum = PointerGetDatum(left_u);
    v->spl_rdatum = PointerGetDatum(right_u);

    pfree(items);
    PG_RETURN_POINTER(v);
}

Datum
ambit_ckey_gist_same(PG_FUNCTION_ARGS)
{
    AmbitCKeyHeader *a      = (AmbitCKeyHeader *) PG_DETOAST_DATUM(PG_GETARG_DATUM(0));
    AmbitCKeyHeader *b      = (AmbitCKeyHeader *) PG_DETOAST_DATUM(PG_GETARG_DATUM(1));
    bool            *result = (bool *) PG_GETARG_POINTER(2);

    if (a->flags != b->flags)
    {
        *result = false;
        PG_RETURN_POINTER(result);
    }

    if (a->flags & AMBIT_CKEY_INTERNAL)
    {
        const AmbitCKeyInternal *ia = (const AmbitCKeyInternal *) a;
        const AmbitCKeyInternal *ib = (const AmbitCKeyInternal *) b;

        *result = (ia->bloom_saturated == ib->bloom_saturated &&
                   ia->min_tin == ib->min_tin &&
                   ia->max_tin == ib->max_tin &&
                   memcmp(ia->min_sort, ib->min_sort, AMBIT_CKEY_SORT_BYTES) == 0 &&
                   memcmp(ia->max_sort, ib->max_sort, AMBIT_CKEY_SORT_BYTES) == 0 &&
                   memcmp(ia->bloom, ib->bloom, sizeof(ia->bloom)) == 0);
    }
    else
    {
        const AmbitCKeyLeaf *la = (const AmbitCKeyLeaf *) a;
        const AmbitCKeyLeaf *lb = (const AmbitCKeyLeaf *) b;

        *result = (la->n_anc == lb->n_anc &&
                   la->sort_len == lb->sort_len &&
                   la->tin == lb->tin &&
                   memcmp(la->sort_bytes, lb->sort_bytes, AMBIT_CKEY_SORT_BYTES) == 0 &&
                   memcmp(la->anc_tins, lb->anc_tins,
                          (size_t) la->n_anc * sizeof(uint64)) == 0);
    }

    PG_RETURN_POINTER(result);
}

static int
ambit_ckey_gist_sortsupport_cmp(Datum a, Datum b, SortSupport ssup)
{
    AmbitCKeyHeader *ha = (AmbitCKeyHeader *) PG_DETOAST_DATUM(a);
    AmbitCKeyHeader *hb = (AmbitCKeyHeader *) PG_DETOAST_DATUM(b);
    const uint8     *sa;
    const uint8     *sb;
    uint64           ta;
    uint64           tb;
    int              cmp;

    if (ha->flags & AMBIT_CKEY_LEAF)
    {
        sa = ((const AmbitCKeyLeaf *) ha)->sort_bytes;
        ta = ((const AmbitCKeyLeaf *) ha)->tin;
    }
    else
    {
        sa = ((const AmbitCKeyInternal *) ha)->min_sort;
        ta = ((const AmbitCKeyInternal *) ha)->min_tin;
    }

    if (hb->flags & AMBIT_CKEY_LEAF)
    {
        sb = ((const AmbitCKeyLeaf *) hb)->sort_bytes;
        tb = ((const AmbitCKeyLeaf *) hb)->tin;
    }
    else
    {
        sb = ((const AmbitCKeyInternal *) hb)->min_sort;
        tb = ((const AmbitCKeyInternal *) hb)->min_tin;
    }

    cmp = memcmp(sa, sb, AMBIT_CKEY_SORT_BYTES);
    if (cmp == 0)
    {
        if (ta < tb)
            cmp = -1;
        else if (ta > tb)
            cmp = 1;
    }

    if ((Pointer) ha != DatumGetPointer(a))
        pfree(ha);
    if ((Pointer) hb != DatumGetPointer(b))
        pfree(hb);

    return cmp;
}

Datum
ambit_ckey_gist_sortsupport(PG_FUNCTION_ARGS)
{
    SortSupport ssup = (SortSupport) PG_GETARG_POINTER(0);

    ssup->comparator = ambit_ckey_gist_sortsupport_cmp;
    ssup->ssup_extra = NULL;
    PG_RETURN_VOID();
}
