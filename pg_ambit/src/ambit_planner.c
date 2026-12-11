/*
 * Copyright (c) 2026 Genius Technology, Inc.
 * SPDX-License-Identifier: AGPL-3.0-only OR LicenseRef-AmbitDB-Commercial
 *
 * ambit_planner.c
 *   PostgreSQL C planner hook (set_rel_pathlist_hook) + CustomScan executor
 *   (AmbitSubtreeIndexScan) for single-copy Subtree-Aware Sort+Bloom GiST
 *   indexes in both Track 1 (stateless ambit.visible) and Track 2 (indexed RLS).
 */
#include "ambit.h"

#include "access/gist.h"
#include "access/gist_private.h"
#include "access/htup_details.h"
#include "access/relscan.h"
#include "access/skey.h"
#include "access/stratnum.h"
#include "access/table.h"
#include "access/tableam.h"
#include "catalog/pg_am.h"
#include "catalog/pg_amop.h"
#include "catalog/pg_operator.h"
#include "catalog/pg_type.h"
#include "commands/explain.h"
#include "executor/executor.h"
#include "executor/tuptable.h"
#include "nodes/extensible.h"
#include "nodes/makefuncs.h"
#include "nodes/nodeFuncs.h"
#include "nodes/pathnodes.h"
#include "nodes/pg_list.h"
#include "nodes/plannodes.h"
#include "nodes/primnodes.h"
#include "nodes/value.h"
#include "optimizer/clauses.h"
#include "optimizer/optimizer.h"
#include "optimizer/pathnode.h"
#include "optimizer/paths.h"
#include "optimizer/restrictinfo.h"
#include "parser/parse_coerce.h"
#include "parser/parsetree.h"
#include "storage/bufmgr.h"
#include "storage/itemptr.h"
#include "utils/array.h"
#include "utils/catcache.h"
#include "utils/lsyscache.h"
#include "utils/pg_locale.h"
#include "utils/rel.h"
#include "utils/sortsupport.h"
#include "utils/syscache.h"

/* Auth evaluation mode for AmbitSubtreeIndexScan */
typedef enum AmbitScanAuthMode
{
    AMBIT_SCAN_NONE          = 0,
    AMBIT_SCAN_TRACK1_SINGLE = 1, /* ambit.visible(res_col, principal_id, perm) */
    AMBIT_SCAN_TRACK1_ARRAY  = 2, /* ambit.visible(res_col, principal_ids[], perm) */
    AMBIT_SCAN_TRACK2_RLS    = 3  /* _ambit_tin <@ ambit.auth_query(perm, ...) */
} AmbitScanAuthMode;

/* Bound direction on first post-prefix sort column (in logical SQL column order) */
typedef enum AmbitBoundKind
{
    AMBIT_BOUND_NONE = 0,
    AMBIT_BOUND_LE   = 1, /* col <= bound_val */
    AMBIT_BOUND_GE   = 2  /* col >= bound_val */
} AmbitBoundKind;

/* Cached composite ckey index metadata for a relation */
typedef struct AmbitPlannerCKeyIndex
{
    Oid   index_oid;
    char  index_name[NAMEDATALEN];
    char  source_btree_name[NAMEDATALEN];
    char  resource_column[NAMEDATALEN];
    int   n_cols;
    int16 col_attnums[AMBIT_CKEY_MAX_COLS];
    Oid   col_typiids[AMBIT_CKEY_MAX_COLS];
    bool  col_notnull[AMBIT_CKEY_MAX_COLS];
    Oid   col_collations[AMBIT_CKEY_MAX_COLS];
    bool  col_descs[AMBIT_CKEY_MAX_COLS];
    bool  col_nulls_first[AMBIT_CKEY_MAX_COLS];
} AmbitPlannerCKeyIndex;

#define AMBIT_PLANNER_CACHE_SLOTS 16

typedef struct AmbitPlannerRelCache
{
    bool                   valid;
    TransactionId          xid;
    CommandId              cid;
    Oid                    relid;
    int16                  res_attnum;
    int16                  tin_attnum;
    char                   resource_type[AMBIT_MAX_PRINCIPAL_LEN];
    int                    n_indexes;
    AmbitPlannerCKeyIndex *indexes; /* allocated in TopTransactionContext */
} AmbitPlannerRelCache;

static AmbitPlannerRelCache    g_planner_cache[AMBIT_PLANNER_CACHE_SLOTS];
static int                     g_planner_cache_next = 0;
static set_rel_pathlist_hook_type prev_set_rel_pathlist = NULL;

/* CustomPath wrapper carrying matched metadata until PlanCustomPath */
typedef struct AmbitSubtreePath
{
    CustomPath             cpath;
    AmbitScanAuthMode      auth_mode;
    Oid                    index_oid;
    char                   index_name[NAMEDATALEN];
    char                   source_btree_name[NAMEDATALEN];
    char                   resource_type[AMBIT_MAX_PRINCIPAL_LEN];
    bool                   reverse;
    Expr                  *principal_expr;
    Expr                  *perm_expr;
    int                    n_eq_cols;
    int16                  eq_attnums[AMBIT_CKEY_MAX_COLS];
    Oid                    eq_typiids[AMBIT_CKEY_MAX_COLS];
    Oid                    eq_collations[AMBIT_CKEY_MAX_COLS];
    bool                   eq_descs[AMBIT_CKEY_MAX_COLS];
    bool                   eq_nulls_first[AMBIT_CKEY_MAX_COLS];
    Expr                  *eq_exprs[AMBIT_CKEY_MAX_COLS];
    AmbitBoundKind         bound_kind;
    Oid                    bound_typid;
    Oid                    bound_collid;
    bool                   bound_idx_desc;
    bool                   bound_idx_nulls_first;
    Expr                  *bound_expr;
    int                    n_sort_cols;
    int16                  sort_attnums[AMBIT_CKEY_MAX_COLS];
    Oid                    sort_opnos[AMBIT_CKEY_MAX_COLS];
    Oid                    sort_collations[AMBIT_CKEY_MAX_COLS];
    bool                   sort_nulls_first[AMBIT_CKEY_MAX_COLS];
} AmbitSubtreePath;

/* Priority queue entry over GiST internal pages and leaf tuples */
typedef struct AmbitPQEntry
{
    uint8           sort_bytes[AMBIT_CKEY_SORT_BYTES];
    bool            is_leaf;
    bool            sort_truncated;
    BlockNumber     blkno;
    XLogRecPtr      parent_lsn;
    ItemPointerData heap_tid;
} AmbitPQEntry;

/* Runtime state for AmbitSubtreeIndexScan */
typedef struct AmbitSubtreeScanState
{
    CustomScanState        css;
    AmbitScanAuthMode      auth_mode;
    Oid                    index_oid;
    char                   index_name[NAMEDATALEN];
    char                   source_btree_name[NAMEDATALEN];
    char                   resource_type[AMBIT_MAX_PRINCIPAL_LEN];
    bool                   reverse;

    /* Compiled runtime expressions */
    ExprState             *principal_estate;
    ExprState             *perm_estate;

    int                    n_eq_cols;
    Oid                    eq_typiids[AMBIT_CKEY_MAX_COLS];
    Oid                    eq_collations[AMBIT_CKEY_MAX_COLS];
    bool                   eq_descs[AMBIT_CKEY_MAX_COLS];
    bool                   eq_nulls_first[AMBIT_CKEY_MAX_COLS];
    ExprState             *eq_estates[AMBIT_CKEY_MAX_COLS];

    AmbitBoundKind         bound_kind;
    Oid                    bound_typid;
    Oid                    bound_collid;
    bool                   bound_idx_desc;
    bool                   bound_idx_nulls_first;
    ExprState             *bound_estate;

    int                    n_sort_cols;
    int16                  sort_attnums[AMBIT_CKEY_MAX_COLS];
    Oid                    sort_opnos[AMBIT_CKEY_MAX_COLS];
    Oid                    sort_collations[AMBIT_CKEY_MAX_COLS];
    bool                   sort_nulls_first[AMBIT_CKEY_MAX_COLS];
    SortSupportData        ssup[AMBIT_CKEY_MAX_COLS];
    bool                   ssup_ready;

    /* Opened GiST index & heap table index fetcher */
    Relation               index_rel;
    IndexFetchTableData   *index_fetch;
    TupleTableSlot        *fetch_slot;
    MemoryContext          scan_cxt;

    /* Per-scan resolved authorization intervals & Bloom probes */
    bool                   scan_initialized;
    bool                   scan_empty;
    bool                   is_admin;
    uint32                 n_intervals;
    AmbitInterval         *intervals;
    uint64                 min_auth_tin;
    uint64                 max_auth_tin;
    bool                   use_bloom;
    uint32                 n_scopes;
    uint64                *scope_tins;

    /* Per-scan encoded prefix & range bounds */
    int                    prefix_len;
    uint8                  prefix_bytes[AMBIT_CKEY_SORT_BYTES];
    bool                   has_low_bound;
    uint8                  low_bound[AMBIT_CKEY_SORT_BYTES];
    bool                   has_high_bound;
    uint8                  high_bound[AMBIT_CKEY_SORT_BYTES];

    /* Binary min-heap priority queue */
    AmbitPQEntry          *pq;
    int                    pq_len;
    int                    pq_cap;

    /* Active HOT chain fetch state for single non-tied leaf */
    bool                   hot_active;
    ItemPointerData        hot_tid;
    bool                   hot_call_again;

    /* Buffered tie-broken MinimalTuples when M >= 2 leaves share 64-byte sort_bytes */
    MinimalTuple          *tie_tuples;
    int                    tie_count;
    int                    tie_pos;
    int                    tie_cap;
    TupleTableSlot        *cmp_slot1;
    TupleTableSlot        *cmp_slot2;
} AmbitSubtreeScanState;

static Plan *ambit_plan_custom_path(PlannerInfo *root,
                                    RelOptInfo *rel,
                                    CustomPath *best_path,
                                    List *tlist,
                                    List *clauses,
                                    List *custom_plans);
static Node *ambit_create_custom_scan_state(CustomScan *cscan);
static void ambit_begin_custom_scan(CustomScanState *node, EState *estate, int eflags);
static TupleTableSlot *ambit_exec_custom_scan(CustomScanState *node);
static void ambit_end_custom_scan(CustomScanState *node);
static void ambit_rescan_custom_scan(CustomScanState *node);
static void ambit_explain_custom_scan(CustomScanState *node, List *ancestors, ExplainState *es);

static const CustomPathMethods ambit_subtree_path_methods = {
    .CustomName = "AmbitSubtreeIndexScan",
    .PlanCustomPath = ambit_plan_custom_path,
    .ReparameterizeCustomPathByChild = NULL
};

static const CustomScanMethods ambit_subtree_scan_methods = {
    .CustomName = "AmbitSubtreeIndexScan",
    .CreateCustomScanState = ambit_create_custom_scan_state
};

static const CustomExecMethods ambit_subtree_exec_methods = {
    .CustomName = "AmbitSubtreeIndexScan",
    .BeginCustomScan = ambit_begin_custom_scan,
    .ExecCustomScan = ambit_exec_custom_scan,
    .EndCustomScan = ambit_end_custom_scan,
    .ReScanCustomScan = ambit_rescan_custom_scan,
    .ExplainCustomScan = ambit_explain_custom_scan
};

void
ambit_planner_xact_reset(void)
{
    memset(g_planner_cache, 0, sizeof(g_planner_cache));
    g_planner_cache_next = 0;
}

/* ============================================================================
 * Relation CKey Metadata Cache Loader
 * ============================================================================ */
static const AmbitPlannerRelCache *
ambit_get_planner_rel_cache(Oid relid)
{
    TransactionId         cur_xid = GetTopTransactionIdIfAny();
    CommandId             cur_cid = GetCurrentCommandId(false);
    AmbitPlannerRelCache *slot;
    AmbitSysCtx           sys_ctx;
    Oid                   sys_nsp;
    int                   i;

    for (i = 0; i < AMBIT_PLANNER_CACHE_SLOTS; i++)
    {
        const AmbitPlannerRelCache *e = &g_planner_cache[i];
        if (e->valid && e->xid == cur_xid && e->cid == cur_cid && e->relid == relid)
            return e;
    }

    sys_nsp = get_namespace_oid("ambit_sys", true);
    if (!OidIsValid(sys_nsp) || !OidIsValid(get_relname_relid("ckey_indexes", sys_nsp)))
        return NULL;

    slot = &g_planner_cache[g_planner_cache_next];
    g_planner_cache_next = (g_planner_cache_next + 1) % AMBIT_PLANNER_CACHE_SLOTS;
    memset(slot, 0, sizeof(*slot));
    slot->valid = (TopTransactionContext != NULL);
    slot->xid = cur_xid;
    slot->cid = cur_cid;
    slot->relid = relid;
    slot->tin_attnum = get_attnum(relid, "_ambit_tin");

    ambit_sys_enter(&sys_ctx);
    PG_TRY();
    {
        int  ret;
        char res_col_buf[NAMEDATALEN] = {0};
        bool has_idx_tbl = OidIsValid(get_relname_relid("indexed_tables", sys_nsp));

        if (SPI_connect() != SPI_OK_CONNECT)
            elog(ERROR, "ambit: SPI_connect failed in get_planner_rel_cache");

        ret = SPI_execute_with_args(
            "SELECT resource_column, resource_type "
            "FROM ambit.table_policies WHERE table_regclass = $1 AND owner_column IS NULL",
            1, (Oid[1]){REGCLASSOID}, (Datum[1]){ObjectIdGetDatum(relid)}, (char[1]){' '},
            true, 1);
        if (ret == SPI_OK_SELECT && SPI_processed == 1)
        {
            bool  isnull;
            Datum d = SPI_getbinval(SPI_tuptable->vals[0], SPI_tuptable->tupdesc, 1, &isnull);
            if (!isnull)
            {
                char *s = TextDatumGetCString(d);
                strlcpy(res_col_buf, s, sizeof(res_col_buf));
                pfree(s);
            }
            d = SPI_getbinval(SPI_tuptable->vals[0], SPI_tuptable->tupdesc, 2, &isnull);
            if (!isnull)
            {
                char *s = TextDatumGetCString(d);
                strlcpy(slot->resource_type, s, sizeof(slot->resource_type));
                pfree(s);
            }
        }
        else if (has_idx_tbl)
        {
            ret = SPI_execute_with_args(
                "SELECT resource_column, resource_type "
                "FROM ambit_sys.indexed_tables WHERE table_regclass = $1",
                1, (Oid[1]){REGCLASSOID}, (Datum[1]){ObjectIdGetDatum(relid)}, (char[1]){' '},
                true, 1);
            if (ret == SPI_OK_SELECT && SPI_processed == 1)
            {
                bool  isnull;
                Datum d = SPI_getbinval(SPI_tuptable->vals[0], SPI_tuptable->tupdesc, 1, &isnull);
                if (!isnull)
                {
                    char *s = TextDatumGetCString(d);
                    strlcpy(res_col_buf, s, sizeof(res_col_buf));
                    pfree(s);
                }
                d = SPI_getbinval(SPI_tuptable->vals[0], SPI_tuptable->tupdesc, 2, &isnull);
                if (!isnull)
                {
                    char *s = TextDatumGetCString(d);
                    strlcpy(slot->resource_type, s, sizeof(slot->resource_type));
                    pfree(s);
                }
            }
        }

        if (res_col_buf[0] != '\0')
            slot->res_attnum = get_attnum(relid, res_col_buf);

        /* Auto-infer resource_type from 1 existing row when index_table omitted p_resource_type */
        if (slot->resource_type[0] == '\0' && res_col_buf[0] != '\0' && slot->res_attnum > 0)
        {
            char *nsp_name = get_namespace_name(get_rel_namespace(relid));
            char *rel_name = get_rel_name(relid);

            if (nsp_name != NULL && rel_name != NULL)
            {
                StringInfoData q;
                initStringInfo(&q);
                appendStringInfo(&q,
                    "SELECT r.resource_type FROM %s.%s t "
                    "JOIN ambit.resources r ON r.id = t.%s LIMIT 1",
                    quote_identifier(nsp_name),
                    quote_identifier(rel_name),
                    quote_identifier(res_col_buf));
                ret = SPI_execute(q.data, true, 1);
                if (ret == SPI_OK_SELECT && SPI_processed == 1)
                {
                    bool  isnull;
                    Datum d = SPI_getbinval(SPI_tuptable->vals[0], SPI_tuptable->tupdesc, 1, &isnull);
                    if (!isnull)
                    {
                        char *s = TextDatumGetCString(d);
                        strlcpy(slot->resource_type, s, sizeof(slot->resource_type));
                        pfree(s);
                    }
                }
                pfree(q.data);
            }
            if (nsp_name) pfree(nsp_name);
            if (rel_name) pfree(rel_name);
        }

        ret = SPI_execute_with_args(
            "SELECT ck.index_oid, ck.index_name, COALESCE(ck.source_btree_name, ''), "
            "       ck.resource_column, ck.col_attnums, ck.col_collations, "
            "       ck.col_descs, ck.col_nulls_first "
            "FROM ambit_sys.ckey_indexes ck "
            "JOIN pg_catalog.pg_index gi ON gi.indexrelid = ck.index_oid AND gi.indisvalid AND gi.indisready "
            "WHERE ck.table_regclass = $1 "
            "ORDER BY ck.index_name",
            1, (Oid[1]){REGCLASSOID}, (Datum[1]){ObjectIdGetDatum(relid)}, (char[1]){' '},
            true, 0);

        if (ret == SPI_OK_SELECT && SPI_processed > 0 && TopTransactionContext != NULL)
        {
            Relation               heap_rel = table_open(relid, AccessShareLock);
            TupleDesc              heap_td = RelationGetDescr(heap_rel);
            AmbitPlannerCKeyIndex *arr = (AmbitPlannerCKeyIndex *) MemoryContextAllocZero(
                TopTransactionContext, sizeof(AmbitPlannerCKeyIndex) * SPI_processed);
            uint64                 r;
            int                    kept = 0;

            for (r = 0; r < SPI_processed; r++)
            {
                HeapTuple  tup = SPI_tuptable->vals[r];
                TupleDesc  td = SPI_tuptable->tupdesc;
                bool       n1, n2, n3, n4, n5, n6, n7, n8;
                Datum      d1 = SPI_getbinval(tup, td, 1, &n1);
                Datum      d2 = SPI_getbinval(tup, td, 2, &n2);
                Datum      d3 = SPI_getbinval(tup, td, 3, &n3);
                Datum      d4 = SPI_getbinval(tup, td, 4, &n4);
                Datum      d5 = SPI_getbinval(tup, td, 5, &n5);
                Datum      d6 = SPI_getbinval(tup, td, 6, &n6);
                Datum      d7 = SPI_getbinval(tup, td, 7, &n7);
                Datum      d8 = SPI_getbinval(tup, td, 8, &n8);
                ArrayType *a_att, *a_coll, *a_desc, *a_nf;
                int        nc;
                int        c;
                bool       cols_ok = true;
                char      *s;

                if (n1 || n2 || n4 || n5 || n6 || n7 || n8)
                    continue;

                a_att = DatumGetArrayTypeP(d5);
                a_coll = DatumGetArrayTypeP(d6);
                a_desc = DatumGetArrayTypeP(d7);
                a_nf = DatumGetArrayTypeP(d8);
                nc = ArrayGetNItems(ARR_NDIM(a_att), ARR_DIMS(a_att));
                if (nc <= 0 || nc > AMBIT_CKEY_MAX_COLS ||
                    ARR_HASNULL(a_att) || ARR_HASNULL(a_coll) ||
                    ARR_HASNULL(a_desc) || ARR_HASNULL(a_nf) ||
                    ArrayGetNItems(ARR_NDIM(a_coll), ARR_DIMS(a_coll)) != nc ||
                    ArrayGetNItems(ARR_NDIM(a_desc), ARR_DIMS(a_desc)) != nc ||
                    ArrayGetNItems(ARR_NDIM(a_nf), ARR_DIMS(a_nf)) != nc)
                    continue;

                arr[kept].index_oid = DatumGetObjectId(d1);
                s = TextDatumGetCString(d2);
                strlcpy(arr[kept].index_name, s, NAMEDATALEN);
                pfree(s);
                if (!n3)
                {
                    s = TextDatumGetCString(d3);
                    strlcpy(arr[kept].source_btree_name, s, NAMEDATALEN);
                    pfree(s);
                }
                s = TextDatumGetCString(d4);
                strlcpy(arr[kept].resource_column, s, NAMEDATALEN);
                pfree(s);

                arr[kept].n_cols = nc;
                memcpy(arr[kept].col_attnums, ARR_DATA_PTR(a_att), sizeof(int16) * nc);
                memcpy(arr[kept].col_collations, ARR_DATA_PTR(a_coll), sizeof(Oid) * nc);
                memcpy(arr[kept].col_descs, ARR_DATA_PTR(a_desc), sizeof(bool) * nc);
                memcpy(arr[kept].col_nulls_first, ARR_DATA_PTR(a_nf), sizeof(bool) * nc);

                for (c = 0; c < nc; c++)
                {
                    int16 attno = arr[kept].col_attnums[c];
                    if (attno <= 0 || attno > heap_td->natts ||
                        TupleDescAttr(heap_td, attno - 1)->attisdropped)
                    {
                        cols_ok = false;
                        break;
                    }
                    arr[kept].col_typiids[c] = TupleDescAttr(heap_td, attno - 1)->atttypid;
                    arr[kept].col_notnull[c] = TupleDescAttr(heap_td, attno - 1)->attnotnull;
                    if (!OidIsValid(arr[kept].col_collations[c]))
                        arr[kept].col_collations[c] = TupleDescAttr(heap_td, attno - 1)->attcollation;
                }

                if (!cols_ok)
                    continue;

                if (slot->res_attnum <= 0)
                    slot->res_attnum = get_attnum(relid, arr[kept].resource_column);

                kept++;
            }

            table_close(heap_rel, AccessShareLock);
            slot->n_indexes = kept;
            slot->indexes = arr;
        }

        SPI_finish();
    }
    PG_FINALLY();
    {
        ambit_sys_exit(&sys_ctx);
    }
    PG_END_TRY();

    return slot;
}

/* ============================================================================
 * Planner Expression & PathKey Matching Helpers
 * ============================================================================ */
static Var *
ambit_unwrap_rel_var(Expr *expr, Index relid)
{
    while (expr != NULL && IsA(expr, RelabelType))
        expr = ((RelabelType *) expr)->arg;

    if (expr != NULL && IsA(expr, Var))
    {
        Var *v = (Var *) expr;
        if (v->varno == relid && v->varlevelsup == 0 && v->varattno > 0)
            return v;
    }
    return NULL;
}

static bool
ambit_expr_is_rel_free_stable(PlannerInfo *root, RelOptInfo *rel, Expr *expr)
{
    Relids varnos;

    if (expr == NULL)
        return false;
    if (contain_volatile_functions((Node *) expr))
        return false;
    varnos = pull_varnos(root, (Node *) expr);
    if (bms_is_member(rel->relid, varnos))
        return false;
    return true;
}

static bool
ambit_is_int_family(Oid t)
{
    return (t == INT2OID || t == INT4OID || t == INT8OID);
}

static bool
ambit_expr_encodable_as_col(Expr *expr, Oid col_typid)
{
    Oid etype = exprType((Node *) expr);
    Oid base_col = col_typid;
    Oid base_exp = etype;

    if (get_typtype(base_col) == TYPTYPE_DOMAIN)
        base_col = getBaseType(base_col);
    if (get_typtype(base_exp) == TYPTYPE_DOMAIN)
        base_exp = getBaseType(base_exp);

    if (base_exp == base_col)
        return true;
    if (IsBinaryCoercible(base_exp, base_col))
        return true;
    if (ambit_is_int_family(base_exp) && ambit_is_int_family(base_col))
        return true;
    return false;
}

static bool
ambit_collation_is_deterministic(Oid collid)
{
    pg_locale_t loc;

    if (!OidIsValid(collid) || lc_collate_is_c(collid))
        return true;
    loc = pg_newlocale_from_collation(collid);
    return (loc == NULL || pg_locale_deterministic(loc));
}

static bool
ambit_op_is_btree_strategy(Oid opno, int *out_strat)
{
    CatCList *opclist;
    int           i;
    bool          found = false;

    /* Search AMOPOPID syscache list for any btree opfamily containing opno */
    opclist = SearchSysCacheList1(AMOPOPID, ObjectIdGetDatum(opno));
    for (i = 0; i < opclist->n_members; i++)
    {
        HeapTuple         amoptup = &opclist->members[i]->tuple;
        Form_pg_amop      amop = (Form_pg_amop) GETSTRUCT(amoptup);

        if (amop->amopmethod == BTREE_AM_OID && amop->amoppurpose == AMOP_SEARCH)
        {
            if (out_strat)
                *out_strat = amop->amopstrategy;
            found = true;
            break;
        }
    }
    ReleaseSysCacheList(opclist);
    return found;
}

static int
ambit_commute_bt_strategy(int strat)
{
    switch (strat)
    {
        case BTLessStrategyNumber:         return BTGreaterStrategyNumber;
        case BTLessEqualStrategyNumber:    return BTGreaterEqualStrategyNumber;
        case BTEqualStrategyNumber:        return BTEqualStrategyNumber;
        case BTGreaterEqualStrategyNumber: return BTLessEqualStrategyNumber;
        case BTGreaterStrategyNumber:      return BTLessStrategyNumber;
        default:                           return 0;
    }
}

static bool
ambit_extract_col_op_const(PlannerInfo *root, RelOptInfo *rel, Expr *clause,
                           int16 attnum, Oid col_typid, Oid col_collid,
                           int *out_bt_strat, Expr **out_val_expr)
{
    OpExpr *op;
    Expr   *left;
    Expr   *right;
    Var    *v;
    Expr   *other = NULL;
    bool    var_on_left = false;
    int     strat = 0;

    if (clause == NULL || !IsA(clause, OpExpr))
        return false;

    op = (OpExpr *) clause;
    if (list_length(op->args) != 2)
        return false;

    left = (Expr *) linitial(op->args);
    right = (Expr *) lsecond(op->args);

    v = ambit_unwrap_rel_var(left, rel->relid);
    if (v != NULL && v->varattno == attnum)
    {
        var_on_left = true;
        other = right;
    }
    else
    {
        v = ambit_unwrap_rel_var(right, rel->relid);
        if (v != NULL && v->varattno == attnum)
        {
            var_on_left = false;
            other = left;
        }
    }

    if (other == NULL || !ambit_expr_is_rel_free_stable(root, rel, other))
        return false;

    if (!ambit_expr_encodable_as_col(other, col_typid))
        return false;

    if (OidIsValid(col_collid) && OidIsValid(op->inputcollid) && op->inputcollid != col_collid)
        return false;

    if (!ambit_op_is_btree_strategy(op->opno, &strat))
        return false;

    if (!var_on_left)
        strat = ambit_commute_bt_strategy(strat);
    if (strat == 0)
        return false;

    *out_bt_strat = strat;
    *out_val_expr = other;
    return true;
}

static Expr *
ambit_find_col_equality_expr(PlannerInfo *root, RelOptInfo *rel,
                             int16 attnum, Oid col_typid, Oid col_collid)
{
    ListCell *lc;

    if (!ambit_collation_is_deterministic(col_collid))
        return NULL;

    foreach(lc, rel->baserestrictinfo)
    {
        RestrictInfo *rinfo = lfirst_node(RestrictInfo, lc);
        int           strat = 0;
        Expr         *val_expr = NULL;

        if (!bms_is_subset(rinfo->required_relids, rel->relids))
            continue;

        if (ambit_extract_col_op_const(root, rel, rinfo->clause,
                                       attnum, col_typid, col_collid,
                                       &strat, &val_expr) &&
            strat == BTEqualStrategyNumber)
        {
            return val_expr;
        }
    }
    return NULL;
}

/*
 * Extract optional conservative zero-false-negative range bound (col <= V or col >= V)
 * from simple inequalities, RowCompareExpr, or expanded keyset OR-of-AND clauses.
 */
static void
ambit_find_col_range_bound(PlannerInfo *root, RelOptInfo *rel,
                           int16 attnum, Oid col_typid, Oid col_collid,
                           AmbitBoundKind *out_kind, Expr **out_expr)
{
    ListCell *lc;

    *out_kind = AMBIT_BOUND_NONE;
    *out_expr = NULL;

    foreach(lc, rel->baserestrictinfo)
    {
        RestrictInfo *rinfo = lfirst_node(RestrictInfo, lc);
        Expr         *clause = rinfo->clause;
        int           strat = 0;
        Expr         *val_expr = NULL;

        if (!bms_is_subset(rinfo->required_relids, rel->relids))
            continue;

        /* 1. Direct single-column inequality: col < V, col <= V, col > V, col >= V */
        if (ambit_extract_col_op_const(root, rel, clause, attnum, col_typid, col_collid,
                                       &strat, &val_expr))
        {
            if (strat == BTLessStrategyNumber || strat == BTLessEqualStrategyNumber)
            {
                *out_kind = AMBIT_BOUND_LE;
                *out_expr = val_expr;
                return;
            }
            if (strat == BTGreaterStrategyNumber || strat == BTGreaterEqualStrategyNumber)
            {
                *out_kind = AMBIT_BOUND_GE;
                *out_expr = val_expr;
                return;
            }
        }

        /* 2. SQL RowCompareExpr: (col, id) < ($c1, $c2) */
        if (clause != NULL && IsA(clause, RowCompareExpr))
        {
            RowCompareExpr *rc = (RowCompareExpr *) clause;
            if (rc->largs != NIL && rc->rargs != NIL)
            {
                Expr *la = (Expr *) linitial(rc->largs);
                Expr *ra = (Expr *) linitial(rc->rargs);
                Var  *lv = ambit_unwrap_rel_var(la, rel->relid);
                Oid   icoll = (rc->inputcollids != NIL) ? linitial_oid(rc->inputcollids) : InvalidOid;

                if (lv != NULL && lv->varattno == attnum &&
                    (!OidIsValid(col_collid) || !OidIsValid(icoll) || icoll == col_collid) &&
                    ambit_expr_is_rel_free_stable(root, rel, ra) &&
                    ambit_expr_encodable_as_col(ra, col_typid))
                {
                    if (rc->rctype == ROWCOMPARE_LT || rc->rctype == ROWCOMPARE_LE)
                    {
                        *out_kind = AMBIT_BOUND_LE;
                        *out_expr = ra;
                        return;
                    }
                    if (rc->rctype == ROWCOMPARE_GT || rc->rctype == ROWCOMPARE_GE)
                    {
                        *out_kind = AMBIT_BOUND_GE;
                        *out_expr = ra;
                        return;
                    }
                }
            }
        }

        /* 3. Expanded keyset cursor OR: (col < V) OR (col = V AND id < V2) */
        if (clause != NULL && is_orclause(clause))
        {
            BoolExpr      *or_expr = (BoolExpr *) clause;
            Expr          *common_val = NULL;
            bool           all_le = true;
            bool           all_ge = true;
            bool           saw_ineq = false;
            ListCell      *blc;

            foreach(blc, or_expr->args)
            {
                Expr *branch = (Expr *) lfirst(blc);
                int   b_strat = 0;
                Expr *b_val = NULL;
                bool  branch_found = false;

                if ( branch != NULL && IsA(branch, RestrictInfo))
                    branch = ((RestrictInfo *) branch)->clause;

                if (is_andclause(branch))
                {
                    ListCell *alc;
                    foreach(alc, ((BoolExpr *) branch)->args)
                    {
                        Expr *sub = (Expr *) lfirst(alc);
                        if (sub != NULL && IsA(sub, RestrictInfo))
                            sub = ((RestrictInfo *) sub)->clause;
                        if (ambit_extract_col_op_const(root, rel, sub, attnum, col_typid, col_collid,
                                                       &b_strat, &b_val))
                        {
                            branch_found = true;
                            break;
                        }
                    }
                }
                else
                {
                    branch_found = ambit_extract_col_op_const(root, rel, branch, attnum, col_typid, col_collid,
                                                              &b_strat, &b_val);
                }

                if (!branch_found || b_val == NULL)
                {
                    all_le = false;
                    all_ge = false;
                    break;
                }

                if (common_val == NULL)
                    common_val = b_val;
                else if (!equal(common_val, b_val))
                {
                    all_le = false;
                    all_ge = false;
                    break;
                }

                if (b_strat == BTLessStrategyNumber || b_strat == BTLessEqualStrategyNumber)
                {
                    all_ge = false;
                    saw_ineq = true;
                }
                else if (b_strat == BTGreaterStrategyNumber || b_strat == BTGreaterEqualStrategyNumber)
                {
                    all_le = false;
                    saw_ineq = true;
                }
                else if (b_strat != BTEqualStrategyNumber)
                {
                    all_le = false;
                    all_ge = false;
                    break;
                }
            }

            if (common_val != NULL && saw_ineq)
            {
                if (all_le)
                {
                    *out_kind = AMBIT_BOUND_LE;
                    *out_expr = common_val;
                    return;
                }
                if (all_ge)
                {
                    *out_kind = AMBIT_BOUND_GE;
                    *out_expr = common_val;
                    return;
                }
            }
        }
    }
}

static bool
ambit_match_pathkey_to_col(PathKey *pk,
                           Index relid,
                           int16 attnum,
                           bool col_notnull,
                           Oid col_collid,
                           bool idx_desc,
                           bool idx_nulls_first,
                           bool *out_fwd_ok,
                           bool *out_rev_ok,
                           Oid *out_sort_opno)
{
    bool      q_desc = (pk->pk_strategy == BTGreaterStrategyNumber);
    bool      q_nf = pk->pk_nulls_first;
    bool      fwd_ok;
    bool      rev_ok;
    ListCell *lc;

    if (pk->pk_strategy != BTLessStrategyNumber &&
        pk->pk_strategy != BTGreaterStrategyNumber)
        return false;

    fwd_ok = (q_desc == idx_desc) && (col_notnull || q_nf == idx_nulls_first);
    rev_ok = (q_desc == !idx_desc) && (col_notnull || q_nf == !idx_nulls_first);
    if (!fwd_ok && !rev_ok)
        return false;

    foreach(lc, pk->pk_eclass->ec_members)
    {
        EquivalenceMember *em = lfirst_node(EquivalenceMember, lc);
        Var               *v;
        Oid                em_type;
        Oid                sort_op;

        if (em->em_is_child && !bms_is_member(relid, em->em_relids))
            continue;

        v = ambit_unwrap_rel_var(em->em_expr, relid);
        if (v == NULL || v->varattno != attnum)
            continue;

        if (OidIsValid(col_collid) && OidIsValid(pk->pk_eclass->ec_collation) &&
            pk->pk_eclass->ec_collation != col_collid)
            continue;

        em_type = exprType((Node *) em->em_expr);
        sort_op = get_opfamily_member(pk->pk_opfamily, em_type, em_type, (int16) pk->pk_strategy);
        if (!OidIsValid(sort_op))
            continue;

        *out_fwd_ok = fwd_ok;
        *out_rev_ok = rev_ok;
        *out_sort_opno = sort_op;
        return true;
    }

    return false;
}

static bool
ambit_detect_auth_clause(PlannerInfo *root,
                         RelOptInfo *rel,
                         const AmbitPlannerRelCache *rcache,
                         AmbitScanAuthMode *out_mode,
                         Expr **out_principal_expr,
                         Expr **out_perm_expr)
{
    Oid       ambit_nsp = get_namespace_oid("ambit", true);
    Oid       sys_nsp = get_namespace_oid("ambit_sys", true);
    ListCell *lc;

    *out_mode = AMBIT_SCAN_NONE;
    *out_principal_expr = NULL;
    *out_perm_expr = NULL;

    if (!OidIsValid(ambit_nsp) || !OidIsValid(sys_nsp))
        return false;

    /* 1. Track 1: ambit.visible(Var(rel, res_attnum), principal_expr, perm_expr) */
    if (rcache->res_attnum > 0)
    {
        foreach(lc, rel->baserestrictinfo)
        {
            RestrictInfo *rinfo = lfirst_node(RestrictInfo, lc);
            FuncExpr     *fe;
            char         *fname;
            Var          *res_var;
            Expr         *p_expr;
            Expr         *perm_expr;
            Oid           p_type;

            if (!bms_is_subset(rinfo->required_relids, rel->relids))
                continue;
            if (rinfo->clause == NULL || !IsA(rinfo->clause, FuncExpr))
                continue;

            fe = (FuncExpr *) rinfo->clause;
            if (list_length(fe->args) != 3)
                continue;
            if (get_func_namespace(fe->funcid) != ambit_nsp)
                continue;

            fname = get_func_name(fe->funcid);
            if (fname == NULL || strcmp(fname, "visible") != 0)
            {
                if (fname) pfree(fname);
                continue;
            }
            pfree(fname);

            res_var = ambit_unwrap_rel_var((Expr *) linitial(fe->args), rel->relid);
            if (res_var == NULL || res_var->varattno != rcache->res_attnum)
                continue;

            p_expr = (Expr *) lsecond(fe->args);
            perm_expr = (Expr *) lthird(fe->args);

            if (!ambit_expr_is_rel_free_stable(root, rel, p_expr) ||
                !ambit_expr_is_rel_free_stable(root, rel, perm_expr))
                continue;

            p_type = exprType((Node *) p_expr);
            if (p_type == TEXTARRAYOID)
                *out_mode = AMBIT_SCAN_TRACK1_ARRAY;
            else
                *out_mode = AMBIT_SCAN_TRACK1_SINGLE;

            *out_principal_expr = p_expr;
            *out_perm_expr = perm_expr;
            return true;
        }
    }

    /* 2. Track 2: _ambit_tin <@ ambit.auth_query(perm_expr, ...) */
    if (rcache->tin_attnum > 0)
    {
        char caller_principal[AMBIT_MAX_PRINCIPAL_LEN];
        bool caller_is_admin = false;

        /* Let unrestricted DB admin roles use native B-tree indexes directly */
        if (ambit_resolve_principal(caller_principal, sizeof(caller_principal),
                                    &caller_is_admin, NULL, 0, NULL, false) &&
            caller_is_admin)
            return false;

        foreach(lc, rel->baserestrictinfo)
        {
            RestrictInfo *rinfo = lfirst_node(RestrictInfo, lc);
            OpExpr       *op;
            char         *opfname;
            Var          *tin_var;
            Expr         *rhs;

            if (!bms_is_subset(rinfo->required_relids, rel->relids))
                continue;
            if (rinfo->clause == NULL || !IsA(rinfo->clause, OpExpr))
                continue;

            op = (OpExpr *) rinfo->clause;
            if (list_length(op->args) != 2)
                continue;
            if (get_func_namespace(op->opfuncid) != sys_nsp)
                continue;

            opfname = get_func_name(op->opfuncid);
            if (opfname == NULL || strcmp(opfname, "tin_matches_query") != 0)
            {
                if (opfname) pfree(opfname);
                continue;
            }
            pfree(opfname);

            tin_var = ambit_unwrap_rel_var((Expr *) linitial(op->args), rel->relid);
            if (tin_var == NULL || tin_var->varattno != rcache->tin_attnum)
                continue;

            rhs = (Expr *) lsecond(op->args);
            if (rhs != NULL && IsA(rhs, FuncExpr))
            {
                FuncExpr *afe = (FuncExpr *) rhs;
                char     *afname = get_func_name(afe->funcid);
                bool      is_aq = (afname != NULL &&
                                   strcmp(afname, "auth_query") == 0 &&
                                   get_func_namespace(afe->funcid) == ambit_nsp);
                if (afname) pfree(afname);

                if (is_aq && list_length(afe->args) >= 1)
                {
                    Expr *perm_expr = (Expr *) linitial(afe->args);
                    if (ambit_expr_is_rel_free_stable(root, rel, perm_expr))
                    {
                        *out_mode = AMBIT_SCAN_TRACK2_RLS;
                        *out_principal_expr = NULL;
                        *out_perm_expr = perm_expr;
                        return true;
                    }
                }
            }
        }
    }

    return false;
}

/* ============================================================================
 * set_rel_pathlist_hook: Inject AmbitSubtreeIndexScan CustomPath
 * ============================================================================ */
static void
ambit_set_rel_pathlist(PlannerInfo *root,
                       RelOptInfo *rel,
                       Index rti,
                       RangeTblEntry *rte)
{
    const AmbitPlannerRelCache   *rcache;
    AmbitScanAuthMode             auth_mode = AMBIT_SCAN_NONE;
    Expr                         *principal_expr = NULL;
    Expr                         *perm_expr = NULL;
    List                         *target_pks;
    int                           n_pks;
    PathKey                      *pk0;
    const AmbitPlannerCKeyIndex  *best_idx = NULL;
    bool                          best_reverse = false;
    int                           best_n_eq = -1;
    Expr                         *best_eq_exprs[AMBIT_CKEY_MAX_COLS];
    Oid                           best_sort_opnos[AMBIT_CKEY_MAX_COLS];
    bool                          best_sort_nf[AMBIT_CKEY_MAX_COLS];
    int                           i;

    if (prev_set_rel_pathlist)
        prev_set_rel_pathlist(root, rel, rti, rte);

    if (!IsTransactionState() || !ActiveSnapshotSet())
        return;
    if (root->parse == NULL || root->parse->commandType != CMD_SELECT)
        return;
    if (root->parse->groupClause != NIL ||
        root->parse->groupingSets != NIL ||
        root->parse->distinctClause != NIL ||
        root->parse->windowClause != NIL ||
        root->parse->hasAggs ||
        root->parse->hasWindowFuncs ||
        root->parse->setOperations != NULL)
        return;
    if (rel->reloptkind != RELOPT_BASEREL || rte->rtekind != RTE_RELATION)
        return;
    if (rte->relkind != RELKIND_RELATION || rte->tablesample != NULL)
        return;

    if (root->sort_pathkeys == NIL)
        return;
    target_pks = root->query_pathkeys;
    if (target_pks == NIL)
        return;

    rcache = ambit_get_planner_rel_cache(rte->relid);
    if (rcache == NULL || rcache->n_indexes <= 0)
        return;

    if (!ambit_detect_auth_clause(root, rel, rcache, &auth_mode, &principal_expr, &perm_expr))
        return;

    n_pks = list_length(target_pks);
    if (n_pks <= 0 || n_pks > AMBIT_CKEY_MAX_COLS)
        return;
    pk0 = linitial_node(PathKey, target_pks);

    for (i = 0; i < rcache->n_indexes; i++)
    {
        const AmbitPlannerCKeyIndex *ck = &rcache->indexes[i];
        Expr                        *cand_eq[AMBIT_CKEY_MAX_COLS];
        Oid                          cand_opnos[AMBIT_CKEY_MAX_COLS];
        bool                         cand_nf[AMBIT_CKEY_MAX_COLS];
        int                          p = 0;
        bool                         allow_fwd = true;
        bool                         allow_rev = true;
        bool                         matched = true;
        ListCell                    *pklc;
        int                          j;

        /* Greedily consume leading equality columns before the first ORDER BY pathkey */
        while (p < ck->n_cols)
        {
            bool f_ok = false, r_ok = false;
            Oid  dummy_op = InvalidOid;
            Expr *eq_e;

            if (ambit_match_pathkey_to_col(pk0, rel->relid,
                                           ck->col_attnums[p], ck->col_notnull[p],
                                           ck->col_collations[p],
                                           ck->col_descs[p], ck->col_nulls_first[p],
                                           &f_ok, &r_ok, &dummy_op))
                break;

            eq_e = ambit_find_col_equality_expr(root, rel,
                                                ck->col_attnums[p],
                                                ck->col_typiids[p],
                                                ck->col_collations[p]);
            if (eq_e == NULL)
            {
                matched = false;
                break;
            }
            cand_eq[p] = eq_e;
            p++;
        }

        if (!matched || (p + n_pks) > ck->n_cols)
            continue;

        j = 0;
        foreach(pklc, target_pks)
        {
            PathKey *pk = lfirst_node(PathKey, pklc);
            bool     f_ok = false;
            bool     r_ok = false;
            Oid      sop = InvalidOid;
            int      cidx = p + j;

            if (!ambit_match_pathkey_to_col(pk, rel->relid,
                                            ck->col_attnums[cidx], ck->col_notnull[cidx],
                                            ck->col_collations[cidx],
                                            ck->col_descs[cidx], ck->col_nulls_first[cidx],
                                            &f_ok, &r_ok, &sop))
            {
                matched = false;
                break;
            }

            allow_fwd = allow_fwd && f_ok;
            allow_rev = allow_rev && r_ok;
            if (!allow_fwd && !allow_rev)
            {
                matched = false;
                break;
            }

            cand_opnos[j] = sop;
            cand_nf[j] = pk->pk_nulls_first;
            j++;
        }

        if (!matched)
            continue;

        if (best_idx == NULL ||
            p > best_n_eq ||
            (p == best_n_eq && ck->n_cols < best_idx->n_cols))
        {
            best_idx = ck;
            best_n_eq = p;
            best_reverse = !allow_fwd; /* prefer forward if both valid */
            if (p > 0)
                memcpy(best_eq_exprs, cand_eq, sizeof(Expr *) * p);
            memcpy(best_sort_opnos, cand_opnos, sizeof(Oid) * n_pks);
            memcpy(best_sort_nf, cand_nf, sizeof(bool) * n_pks);
        }
    }

    if (best_idx != NULL)
    {
        AmbitSubtreePath *apath = (AmbitSubtreePath *) palloc0(sizeof(AmbitSubtreePath));
        double            est_rows = (rel->rows > 1.0) ? rel->rows : 1.0;
        int               k;

        apath->cpath.path.type = T_CustomPath;
        apath->cpath.path.pathtype = T_CustomScan;
        apath->cpath.path.parent = rel;
        apath->cpath.path.pathtarget = rel->reltarget;
        apath->cpath.path.param_info = NULL;
        apath->cpath.path.parallel_aware = false;
        apath->cpath.path.parallel_safe = false;
        apath->cpath.path.parallel_workers = 0;
        apath->cpath.path.rows = rel->rows;
        apath->cpath.path.startup_cost = 0.20;
        apath->cpath.path.total_cost = 0.20 + est_rows * 0.02;
        apath->cpath.path.pathkeys = target_pks;

        apath->cpath.flags = 0;
        apath->cpath.custom_paths = NIL;
        apath->cpath.custom_restrictinfo = NIL;
        apath->cpath.custom_private = NIL;
        apath->cpath.methods = &ambit_subtree_path_methods;

        apath->auth_mode = auth_mode;
        apath->index_oid = best_idx->index_oid;
        strlcpy(apath->index_name, best_idx->index_name, NAMEDATALEN);
        strlcpy(apath->source_btree_name, best_idx->source_btree_name, NAMEDATALEN);
        strlcpy(apath->resource_type, rcache->resource_type, sizeof(apath->resource_type));
        apath->reverse = best_reverse;
        apath->principal_expr = principal_expr;
        apath->perm_expr = perm_expr;

        apath->n_eq_cols = best_n_eq;
        for (k = 0; k < best_n_eq; k++)
        {
            apath->eq_attnums[k] = best_idx->col_attnums[k];
            apath->eq_typiids[k] = best_idx->col_typiids[k];
            apath->eq_collations[k] = best_idx->col_collations[k];
            apath->eq_descs[k] = best_idx->col_descs[k];
            apath->eq_nulls_first[k] = best_idx->col_nulls_first[k];
            apath->eq_exprs[k] = best_eq_exprs[k];
        }

        /* Optional conservative range bound on first post-prefix sort column */
        {
            int            sc0 = best_n_eq;
            AmbitBoundKind bkind = AMBIT_BOUND_NONE;
            Expr          *bexpr = NULL;

            ambit_find_col_range_bound(root, rel,
                                       best_idx->col_attnums[sc0],
                                       best_idx->col_typiids[sc0],
                                       best_idx->col_collations[sc0],
                                       &bkind, &bexpr);
            apath->bound_kind = bkind;
            apath->bound_typid = best_idx->col_typiids[sc0];
            apath->bound_collid = best_idx->col_collations[sc0];
            apath->bound_idx_desc = best_idx->col_descs[sc0];
            apath->bound_idx_nulls_first = best_idx->col_nulls_first[sc0];
            apath->bound_expr = bexpr;
        }

        apath->n_sort_cols = n_pks;
        for (k = 0; k < n_pks; k++)
        {
            int cidx = best_n_eq + k;
            apath->sort_attnums[k] = best_idx->col_attnums[cidx];
            apath->sort_opnos[k] = best_sort_opnos[k];
            apath->sort_collations[k] = best_idx->col_collations[cidx];
            apath->sort_nulls_first[k] = best_sort_nf[k];
        }

        add_path(rel, (Path *) &apath->cpath);
    }
}

/* ============================================================================
 * PlanCustomPath -> CustomScan Serialization (100% copyObject-safe PG Nodes!)
 * ============================================================================ */
static Plan *
ambit_plan_custom_path(PlannerInfo *root,
                       RelOptInfo *rel,
                       CustomPath *best_path,
                       List *tlist,
                       List *clauses,
                       List *custom_plans)
{
    AmbitSubtreePath *apath = (AmbitSubtreePath *) best_path;
    CustomScan       *cscan = makeNode(CustomScan);
    List             *cexprs = NIL;
    List             *eq_meta_list = NIL;
    List             *sort_meta_list = NIL;
    List             *bound_meta_list;
    int               i;

    clauses = extract_actual_clauses(clauses, false);

    cscan->scan.plan.targetlist = tlist;
    cscan->scan.plan.qual = clauses;
    cscan->scan.scanrelid = rel->relid;
    cscan->flags = best_path->flags;
    cscan->custom_plans = custom_plans;
    cscan->custom_scan_tlist = NIL;
    cscan->methods = &ambit_subtree_scan_methods;

    /*
     * Pack runtime expressions in custom_exprs in deterministic order:
     *   [0]: perm_expr (always non-NULL)
     *   [1]: principal_expr (if auth_mode == TRACK1_SINGLE or TRACK1_ARRAY)
     *   [...]: eq_exprs[0 .. n_eq_cols - 1]
     *   [last]: bound_expr (if bound_kind != AMBIT_BOUND_NONE)
     */
    cexprs = lappend(cexprs, apath->perm_expr);
    if (apath->auth_mode == AMBIT_SCAN_TRACK1_SINGLE ||
        apath->auth_mode == AMBIT_SCAN_TRACK1_ARRAY)
        cexprs = lappend(cexprs, apath->principal_expr);

    for (i = 0; i < apath->n_eq_cols; i++)
    {
        cexprs = lappend(cexprs, apath->eq_exprs[i]);
        eq_meta_list = lappend(eq_meta_list,
            list_make4_int((int) apath->eq_typiids[i],
                           (int) apath->eq_collations[i],
                           apath->eq_descs[i] ? 1 : 0,
                           apath->eq_nulls_first[i] ? 1 : 0));
    }

    if (apath->bound_kind != AMBIT_BOUND_NONE && apath->bound_expr != NULL)
        cexprs = lappend(cexprs, apath->bound_expr);

    bound_meta_list = list_make5_int((int) apath->bound_kind,
                                     (int) apath->bound_typid,
                                     (int) apath->bound_collid,
                                     apath->bound_idx_desc ? 1 : 0,
                                     apath->bound_idx_nulls_first ? 1 : 0);

    for (i = 0; i < apath->n_sort_cols; i++)
    {
        sort_meta_list = lappend(sort_meta_list,
            list_make4_int((int) apath->sort_attnums[i],
                           (int) apath->sort_opnos[i],
                           (int) apath->sort_collations[i],
                           apath->sort_nulls_first[i] ? 1 : 0));
    }

    cscan->custom_exprs = cexprs;
    cscan->custom_private = list_make5(
        list_make4_int((int) apath->auth_mode,
                       (int) apath->index_oid,
                       apath->reverse ? 1 : 0,
                       apath->n_eq_cols),
        list_make3(makeString(pstrdup(apath->index_name)),
                   makeString(pstrdup(apath->source_btree_name)),
                   makeString(pstrdup(apath->resource_type))),
        eq_meta_list,
        bound_meta_list,
        sort_meta_list);

    return &cscan->scan.plan;
}

static Node *
ambit_create_custom_scan_state(CustomScan *cscan)
{
    AmbitSubtreeScanState *state = (AmbitSubtreeScanState *) palloc0(sizeof(AmbitSubtreeScanState));
    List                  *hdr_ints = (List *) list_nth(cscan->custom_private, 0);
    List                  *hdr_strs = (List *) list_nth(cscan->custom_private, 1);
    List                  *eq_meta = (List *) list_nth(cscan->custom_private, 2);
    List                  *bound_meta = (List *) list_nth(cscan->custom_private, 3);
    List                  *sort_meta = (List *) list_nth(cscan->custom_private, 4);
    ListCell              *lc;
    int                    idx = 0;

    NodeSetTag(state, T_CustomScanState);
    state->css.flags = cscan->flags;
    state->css.methods = &ambit_subtree_exec_methods;

    state->auth_mode = (AmbitScanAuthMode) list_nth_int(hdr_ints, 0);
    state->index_oid = (Oid) list_nth_int(hdr_ints, 1);
    state->reverse = (list_nth_int(hdr_ints, 2) != 0);
    state->n_eq_cols = list_nth_int(hdr_ints, 3);

    strlcpy(state->index_name, strVal(list_nth(hdr_strs, 0)), NAMEDATALEN);
    strlcpy(state->source_btree_name, strVal(list_nth(hdr_strs, 1)), NAMEDATALEN);
    strlcpy(state->resource_type, strVal(list_nth(hdr_strs, 2)), sizeof(state->resource_type));

    idx = 0;
    foreach(lc, eq_meta)
    {
        List *em = (List *) lfirst(lc);
        state->eq_typiids[idx] = (Oid) list_nth_int(em, 0);
        state->eq_collations[idx] = (Oid) list_nth_int(em, 1);
        state->eq_descs[idx] = (list_nth_int(em, 2) != 0);
        state->eq_nulls_first[idx] = (list_nth_int(em, 3) != 0);
        idx++;
    }

    state->bound_kind = (AmbitBoundKind) list_nth_int(bound_meta, 0);
    state->bound_typid = (Oid) list_nth_int(bound_meta, 1);
    state->bound_collid = (Oid) list_nth_int(bound_meta, 2);
    state->bound_idx_desc = (list_nth_int(bound_meta, 3) != 0);
    state->bound_idx_nulls_first = (list_nth_int(bound_meta, 4) != 0);

    idx = 0;
    foreach(lc, sort_meta)
    {
        List *sm = (List *) lfirst(lc);
        state->sort_attnums[idx] = (int16) list_nth_int(sm, 0);
        state->sort_opnos[idx] = (Oid) list_nth_int(sm, 1);
        state->sort_collations[idx] = (Oid) list_nth_int(sm, 2);
        state->sort_nulls_first[idx] = (list_nth_int(sm, 3) != 0);
        idx++;
    }
    state->n_sort_cols = idx;

    return (Node *) state;
}

/* ============================================================================
 * Priority Queue (Min-Heap) Operations
 * ============================================================================ */
static inline bool
ambit_pq_before(const AmbitPQEntry *a, const AmbitPQEntry *b, bool reverse)
{
    int cmp = memcmp(a->sort_bytes, b->sort_bytes, AMBIT_CKEY_SORT_BYTES);

    if (cmp != 0)
        return reverse ? (cmp > 0) : (cmp < 0);

    /* Critical tie invariant: internal pages MUST expand before leaves with equal bound! */
    if (!a->is_leaf && b->is_leaf)
        return true;
    if (a->is_leaf && !b->is_leaf)
        return false;
    return false;
}

static void
ambit_pq_push(AmbitSubtreeScanState *state, const AmbitPQEntry *ent)
{
    MemoryContext oldcxt;
    int           cur;

    if (state->pq_len >= state->pq_cap)
    {
        int new_cap = (state->pq_cap == 0) ? 128 : (state->pq_cap * 2);
        oldcxt = MemoryContextSwitchTo(state->scan_cxt);
        if (state->pq == NULL)
            state->pq = (AmbitPQEntry *) palloc(sizeof(AmbitPQEntry) * new_cap);
        else
            state->pq = (AmbitPQEntry *) repalloc(state->pq, sizeof(AmbitPQEntry) * new_cap);
        state->pq_cap = new_cap;
        MemoryContextSwitchTo(oldcxt);
    }

    cur = state->pq_len++;
    state->pq[cur] = *ent;

    while (cur > 0)
    {
        int parent = (cur - 1) >> 1;
        if (ambit_pq_before(&state->pq[cur], &state->pq[parent], state->reverse))
        {
            AmbitPQEntry tmp = state->pq[parent];
            state->pq[parent] = state->pq[cur];
            state->pq[cur] = tmp;
            cur = parent;
        }
        else
        {
            break;
        }
    }
}

static bool
ambit_pq_pop(AmbitSubtreeScanState *state, AmbitPQEntry *out_ent)
{
    int cur = 0;

    if (state->pq_len <= 0)
        return false;

    *out_ent = state->pq[0];
    state->pq_len--;
    if (state->pq_len > 0)
    {
        state->pq[0] = state->pq[state->pq_len];
        for (;;)
        {
            int left = (cur << 1) + 1;
            int right = left + 1;
            int best = cur;

            if (left < state->pq_len &&
                ambit_pq_before(&state->pq[left], &state->pq[best], state->reverse))
                best = left;
            if (right < state->pq_len &&
                ambit_pq_before(&state->pq[right], &state->pq[best], state->reverse))
                best = right;
            if (best == cur)
                break;

            {
                AmbitPQEntry tmp = state->pq[cur];
                state->pq[cur] = state->pq[best];
                state->pq[best] = tmp;
                cur = best;
            }
        }
    }
    return true;
}

/* ============================================================================
 * Runtime Datum Coercion & Auth / Prefix / Bound Setup
 * ============================================================================ */
static bool
ambit_coerce_datum_for_col(Datum in_val, Oid in_type, Oid col_type, Datum *out_val)
{
    Oid base_in = (get_typtype(in_type) == TYPTYPE_DOMAIN) ? getBaseType(in_type) : in_type;
    Oid base_col = (get_typtype(col_type) == TYPTYPE_DOMAIN) ? getBaseType(col_type) : col_type;

    if (base_in == base_col || IsBinaryCoercible(base_in, base_col))
    {
        *out_val = in_val;
        return true;
    }

    if (ambit_is_int_family(base_in) && ambit_is_int_family(base_col))
    {
        int64 v64 = (base_in == INT2OID) ? (int64) DatumGetInt16(in_val) :
                    (base_in == INT4OID) ? (int64) DatumGetInt32(in_val) :
                                           DatumGetInt64(in_val);

        if (base_col == INT2OID)
        {
            if (v64 < PG_INT16_MIN || v64 > PG_INT16_MAX)
                return false;
            *out_val = Int16GetDatum((int16) v64);
            return true;
        }
        if (base_col == INT4OID)
        {
            if (v64 < PG_INT32_MIN || v64 > PG_INT32_MAX)
                return false;
            *out_val = Int32GetDatum((int32) v64);
            return true;
        }
        *out_val = Int64GetDatum(v64);
        return true;
    }

    return false;
}

static int
cmp_interval_planner(const void *a, const void *b)
{
    const AmbitInterval *ia = (const AmbitInterval *) a;
    const AmbitInterval *ib = (const AmbitInterval *) b;
    if (ia->lo < ib->lo) return -1;
    if (ia->lo > ib->lo) return 1;
    if (ia->hi > ib->hi) return -1;
    if (ia->hi < ib->hi) return 1;
    return 0;
}

static int
cmp_u64_planner(const void *a, const void *b)
{
    uint64 ua = *(const uint64 *) a;
    uint64 ub = *(const uint64 *) b;
    if (ua < ub) return -1;
    if (ua > ub) return 1;
    return 0;
}

static void
ambit_prepare_scan_state(AmbitSubtreeScanState *state)
{
    ExprContext  *econtext = state->css.ss.ps.ps_ExprContext;
    MemoryContext oldcxt;
    bool          perm_null = false;
    Datum         perm_d;
    char         *perm_str = NULL;
    const char   *type_hint = (state->resource_type[0] != '\0') ? state->resource_type : NULL;
    int           i;

    MemoryContextReset(state->scan_cxt);
    state->pq = NULL;
    state->pq_len = 0;
    state->pq_cap = 0;
    state->hot_active = false;
    state->hot_call_again = false;
    state->tie_tuples = NULL;
    state->tie_count = 0;
    state->tie_pos = 0;
    state->tie_cap = 0;

    state->scan_initialized = true;
    state->scan_empty = false;
    state->is_admin = false;
    state->n_intervals = 0;
    state->intervals = NULL;
    state->min_auth_tin = UINT64_MAX;
    state->max_auth_tin = 0;
    state->use_bloom = false;
    state->n_scopes = 0;
    state->scope_tins = NULL;

    state->prefix_len = 0;
    memset(state->prefix_bytes, 0, AMBIT_CKEY_SORT_BYTES);
    state->has_low_bound = false;
    state->has_high_bound = false;

    /* 1. Resolve caller authorization set (matching ambit.visible / ambit.auth_query security!) */
    perm_d = ExecEvalExpr(state->perm_estate, econtext, &perm_null);
    if (!perm_null)
        perm_str = TextDatumGetCString(perm_d);

    if (state->auth_mode == AMBIT_SCAN_TRACK2_RLS)
    {
        char         principal[AMBIT_MAX_PRINCIPAL_LEN];
        char         scope[AMBIT_MAX_PRINCIPAL_LEN];
        bool         is_admin = false;
        bool         has_scope = false;
        AmbitAuthSet auth;

        if (perm_null || perm_str == NULL)
            ereport(ERROR,
                    (errcode(ERRCODE_INVALID_PARAMETER_VALUE),
                     errmsg("ambit.auth_query(): permission_id cannot be NULL")));

        ambit_resolve_principal(principal, sizeof(principal), &is_admin,
                                scope, sizeof(scope), &has_scope, true);
        ambit_compute_auth_set_ext(principal, is_admin, has_scope ? scope : NULL,
                                   perm_str, type_hint, &auth);

        if (auth.is_admin)
        {
            state->is_admin = true;
        }
        else if (auth.n_intervals == 0)
        {
            state->scan_empty = true;
        }
        else
        {
            oldcxt = MemoryContextSwitchTo(state->scan_cxt);
            state->n_intervals = auth.n_intervals;
            state->intervals = (AmbitInterval *) palloc(sizeof(AmbitInterval) * auth.n_intervals);
            memcpy(state->intervals, auth.intervals, sizeof(AmbitInterval) * auth.n_intervals);
            state->min_auth_tin = auth.intervals[0].lo;
            state->max_auth_tin = auth.intervals[auth.n_intervals - 1].hi;

            if (auth.n_scopes > 0 && auth.n_scopes <= AMBIT_MAX_BLOOM_SCOPES)
            {
                state->use_bloom = true;
                state->n_scopes = auth.n_scopes;
                state->scope_tins = (uint64 *) palloc(sizeof(uint64) * auth.n_scopes);
                memcpy(state->scope_tins, auth.scope_tins, sizeof(uint64) * auth.n_scopes);
            }
            MemoryContextSwitchTo(oldcxt);
        }
    }
    else if (state->auth_mode == AMBIT_SCAN_TRACK1_SINGLE)
    {
        AmbitRoleInfo role;
        bool          p_null = false;
        Datum         p_d;

        ambit_lookup_current_role(&role);
        if (role.mode == AMBIT_ROLE_UNREGISTERED)
            ereport(ERROR,
                    (errcode(ERRCODE_INSUFFICIENT_PRIVILEGE),
                     errmsg("ambit.visible(): role \"%s\" is not registered in ambit.db_roles",
                            GetUserNameFromId(GetOuterUserId(), false))));

        p_d = ExecEvalExpr(state->principal_estate, econtext, &p_null);

        if (role.mode != AMBIT_ROLE_ADMIN)
        {
            char caller_principal[AMBIT_MAX_PRINCIPAL_LEN];
            char caller_scope[AMBIT_MAX_PRINCIPAL_LEN];
            bool caller_is_admin = false;
            bool has_scope = false;
            char *p_str;

            ambit_resolve_principal(caller_principal, sizeof(caller_principal),
                                    &caller_is_admin, caller_scope, sizeof(caller_scope),
                                    &has_scope, true);
            if (p_null)
                ereport(ERROR,
                        (errcode(ERRCODE_INSUFFICIENT_PRIVILEGE),
                         errmsg("ambit.visible(): non-admin roles may only check their own principal")));
            p_str = TextDatumGetCString(p_d);
            if (strcmp(p_str, caller_principal) != 0)
            {
                pfree(p_str);
                ereport(ERROR,
                        (errcode(ERRCODE_INSUFFICIENT_PRIVILEGE),
                         errmsg("ambit.visible(): non-admin roles may only check their own principal")));
            }
            pfree(p_str);

            if (perm_null || perm_str == NULL || perm_str[0] == '\0')
            {
                state->scan_empty = true;
            }
            else
            {
                AmbitAuthSet auth;
                ambit_compute_auth_set_ext(caller_principal, false,
                                           has_scope ? caller_scope : NULL,
                                           perm_str, type_hint, &auth);
                if (auth.n_intervals == 0)
                {
                    state->scan_empty = true;
                }
                else
                {
                    oldcxt = MemoryContextSwitchTo(state->scan_cxt);
                    state->n_intervals = auth.n_intervals;
                    state->intervals = (AmbitInterval *) palloc(sizeof(AmbitInterval) * auth.n_intervals);
                    memcpy(state->intervals, auth.intervals, sizeof(AmbitInterval) * auth.n_intervals);
                    state->min_auth_tin = auth.intervals[0].lo;
                    state->max_auth_tin = auth.intervals[auth.n_intervals - 1].hi;
                    if (auth.n_scopes > 0 && auth.n_scopes <= AMBIT_MAX_BLOOM_SCOPES)
                    {
                        state->use_bloom = true;
                        state->n_scopes = auth.n_scopes;
                        state->scope_tins = (uint64 *) palloc(sizeof(uint64) * auth.n_scopes);
                        memcpy(state->scope_tins, auth.scope_tins, sizeof(uint64) * auth.n_scopes);
                    }
                    MemoryContextSwitchTo(oldcxt);
                }
            }
        }
        else
        {
            if (p_null || perm_null || perm_str == NULL || perm_str[0] == '\0')
            {
                state->scan_empty = true;
            }
            else
            {
                char        *p_str = TextDatumGetCString(p_d);
                AmbitAuthSet auth;

                ambit_compute_auth_set_ext(p_str, false, NULL, perm_str, type_hint, &auth);
                pfree(p_str);

                if (auth.n_intervals == 0)
                {
                    state->scan_empty = true;
                }
                else
                {
                    oldcxt = MemoryContextSwitchTo(state->scan_cxt);
                    state->n_intervals = auth.n_intervals;
                    state->intervals = (AmbitInterval *) palloc(sizeof(AmbitInterval) * auth.n_intervals);
                    memcpy(state->intervals, auth.intervals, sizeof(AmbitInterval) * auth.n_intervals);
                    state->min_auth_tin = auth.intervals[0].lo;
                    state->max_auth_tin = auth.intervals[auth.n_intervals - 1].hi;
                    if (auth.n_scopes > 0 && auth.n_scopes <= AMBIT_MAX_BLOOM_SCOPES)
                    {
                        state->use_bloom = true;
                        state->n_scopes = auth.n_scopes;
                        state->scope_tins = (uint64 *) palloc(sizeof(uint64) * auth.n_scopes);
                        memcpy(state->scope_tins, auth.scope_tins, sizeof(uint64) * auth.n_scopes);
                    }
                    MemoryContextSwitchTo(oldcxt);
                }
            }
        }
    }
    else if (state->auth_mode == AMBIT_SCAN_TRACK1_ARRAY)
    {
        AmbitRoleInfo role;
        bool          p_null = false;
        Datum         p_d;

        ambit_lookup_current_role(&role);
        if (role.mode == AMBIT_ROLE_UNREGISTERED)
            ereport(ERROR,
                    (errcode(ERRCODE_INSUFFICIENT_PRIVILEGE),
                     errmsg("ambit.visible(): role \"%s\" is not registered in ambit.db_roles",
                            GetUserNameFromId(GetOuterUserId(), false))));

        p_d = ExecEvalExpr(state->principal_estate, econtext, &p_null);

        if (role.mode != AMBIT_ROLE_ADMIN)
        {
            char       caller_principal[AMBIT_MAX_PRINCIPAL_LEN];
            char       caller_scope[AMBIT_MAX_PRINCIPAL_LEN];
            bool       caller_is_admin = false;
            bool       has_scope = false;
            ArrayType *arr;
            Datum     *elems = NULL;
            bool      *nulls = NULL;
            int        nelems = 0;
            bool       any_self = false;

            ambit_resolve_principal(caller_principal, sizeof(caller_principal),
                                    &caller_is_admin, caller_scope, sizeof(caller_scope),
                                    &has_scope, true);
            if (p_null)
                ereport(ERROR,
                        (errcode(ERRCODE_INSUFFICIENT_PRIVILEGE),
                         errmsg("ambit.visible(): non-admin roles may only check their own principal")));

            arr = DatumGetArrayTypeP(p_d);
            deconstruct_array(arr, TEXTOID, -1, false, TYPALIGN_INT, &elems, &nulls, &nelems);
            for (i = 0; i < nelems; i++)
            {
                char *ps;
                if (nulls[i]) continue;
                ps = TextDatumGetCString(elems[i]);
                if (strcmp(ps, caller_principal) != 0)
                {
                    pfree(ps);
                    if (elems) pfree(elems);
                    if (nulls) pfree(nulls);
                    ereport(ERROR,
                            (errcode(ERRCODE_INSUFFICIENT_PRIVILEGE),
                             errmsg("ambit.visible(): non-admin roles may only check their own principal")));
                }
                any_self = true;
                pfree(ps);
            }
            if (elems) pfree(elems);
            if (nulls) pfree(nulls);

            if (!any_self || perm_null || perm_str == NULL || perm_str[0] == '\0')
            {
                state->scan_empty = true;
            }
            else
            {
                AmbitAuthSet auth;
                ambit_compute_auth_set_ext(caller_principal, false,
                                           has_scope ? caller_scope : NULL,
                                           perm_str, type_hint, &auth);
                if (auth.n_intervals == 0)
                    state->scan_empty = true;
                else
                {
                    oldcxt = MemoryContextSwitchTo(state->scan_cxt);
                    state->n_intervals = auth.n_intervals;
                    state->intervals = (AmbitInterval *) palloc(sizeof(AmbitInterval) * auth.n_intervals);
                    memcpy(state->intervals, auth.intervals, sizeof(AmbitInterval) * auth.n_intervals);
                    state->min_auth_tin = auth.intervals[0].lo;
                    state->max_auth_tin = auth.intervals[auth.n_intervals - 1].hi;
                    if (auth.n_scopes > 0 && auth.n_scopes <= AMBIT_MAX_BLOOM_SCOPES)
                    {
                        state->use_bloom = true;
                        state->n_scopes = auth.n_scopes;
                        state->scope_tins = (uint64 *) palloc(sizeof(uint64) * auth.n_scopes);
                        memcpy(state->scope_tins, auth.scope_tins, sizeof(uint64) * auth.n_scopes);
                    }
                    MemoryContextSwitchTo(oldcxt);
                }
            }
        }
        else if (p_null || perm_null || perm_str == NULL || perm_str[0] == '\0')
        {
            state->scan_empty = true;
        }
        else
        {
            ArrayType     *arr = DatumGetArrayTypeP(p_d);
            Datum         *elems = NULL;
            bool          *nulls = NULL;
            int            nelems = 0;
            uint32         iv_cap = 16, iv_cnt = 0;
            uint32         sc_cap = 16, sc_cnt = 0;
            AmbitInterval *all_ivs;
            uint64        *all_scs;
            bool           bloom_ok = true;

            deconstruct_array(arr, TEXTOID, -1, false, TYPALIGN_INT, &elems, &nulls, &nelems);
            oldcxt = MemoryContextSwitchTo(state->scan_cxt);
            all_ivs = (AmbitInterval *) palloc(sizeof(AmbitInterval) * iv_cap);
            all_scs = (uint64 *) palloc(sizeof(uint64) * sc_cap);

            for (i = 0; i < nelems; i++)
            {
                char        *ps;
                AmbitAuthSet auth;

                if (nulls[i]) continue;
                ps = TextDatumGetCString(elems[i]);
                if (ps[0] == '\0') { pfree(ps); continue; }
                ambit_compute_auth_set_ext(ps, false, NULL, perm_str, type_hint, &auth);
                pfree(ps);

                if (auth.n_intervals == 0)
                    continue;

                while (iv_cnt + auth.n_intervals > iv_cap)
                {
                    iv_cap *= 2;
                    all_ivs = (AmbitInterval *) repalloc(all_ivs, sizeof(AmbitInterval) * iv_cap);
                }
                memcpy(&all_ivs[iv_cnt], auth.intervals, sizeof(AmbitInterval) * auth.n_intervals);
                iv_cnt += auth.n_intervals;

                if (auth.n_scopes == 0 || auth.n_scopes > AMBIT_MAX_BLOOM_SCOPES)
                    bloom_ok = false;
                else if (bloom_ok)
                {
                    while (sc_cnt + auth.n_scopes > sc_cap)
                    {
                        sc_cap *= 2;
                        all_scs = (uint64 *) repalloc(all_scs, sizeof(uint64) * sc_cap);
                    }
                    memcpy(&all_scs[sc_cnt], auth.scope_tins, sizeof(uint64) * auth.n_scopes);
                    sc_cnt += auth.n_scopes;
                }
            }

            if (iv_cnt == 0)
            {
                state->scan_empty = true;
            }
            else
            {
                uint32 out = 0, k;
                qsort(all_ivs, iv_cnt, sizeof(AmbitInterval), cmp_interval_planner);
                for (k = 0; k < iv_cnt; k++)
                {
                    if (out == 0)
                        all_ivs[out++] = all_ivs[k];
                    else if (all_ivs[k].lo <= all_ivs[out - 1].hi + 1)
                    {
                        if (all_ivs[k].hi > all_ivs[out - 1].hi)
                            all_ivs[out - 1].hi = all_ivs[k].hi;
                    }
                    else
                        all_ivs[out++] = all_ivs[k];
                }
                state->n_intervals = out;
                state->intervals = all_ivs;
                state->min_auth_tin = all_ivs[0].lo;
                state->max_auth_tin = all_ivs[out - 1].hi;

                if (bloom_ok && sc_cnt > 0)
                {
                    uint32 sout = 0;
                    qsort(all_scs, sc_cnt, sizeof(uint64), cmp_u64_planner);
                    for (k = 0; k < sc_cnt; k++)
                    {
                        if (sout == 0 || all_scs[k] != all_scs[sout - 1])
                            all_scs[sout++] = all_scs[k];
                    }
                    if (sout <= AMBIT_MAX_BLOOM_SCOPES)
                    {
                        state->use_bloom = true;
                        state->n_scopes = sout;
                        state->scope_tins = all_scs;
                    }
                }
            }
            MemoryContextSwitchTo(oldcxt);
            if (elems) pfree(elems);
            if (nulls) pfree(nulls);
        }
    }

    if (perm_str)
        pfree(perm_str);

    if (state->scan_empty)
        return;

    /* 2. Encode leading equality prefix bytes */
    {
        int  pos = 0;
        bool trunc = false;

        for (i = 0; i < state->n_eq_cols; i++)
        {
            bool  eq_null = false;
            Datum eq_d = ExecEvalExpr(state->eq_estates[i], econtext, &eq_null);
            Datum coerced = (Datum) 0;
            Oid   etype = exprType((Node *) state->eq_estates[i]->expr);
            bool  nondet = false;

            /* SQL `col = NULL` is always UNKNOWN (0 matching rows) */
            if (eq_null)
            {
                state->scan_empty = true;
                return;
            }

            if (!ambit_coerce_datum_for_col(eq_d, etype, state->eq_typiids[i], &coerced))
                break;

            if (!trunc)
            {
                ambit_encode_single_col_sort(coerced, false,
                                             state->eq_typiids[i],
                                             state->eq_collations[i],
                                             state->eq_descs[i],
                                             state->eq_nulls_first[i],
                                             state->prefix_bytes, &pos, &trunc, &nondet);
                if (nondet)
                    break;
            }
        }
        state->prefix_len = pos;
    }

    /* 3. Encode optional conservative range bound on first post-prefix sort column */
    if (state->bound_kind != AMBIT_BOUND_NONE &&
        state->bound_estate != NULL &&
        state->prefix_len < AMBIT_CKEY_SORT_BYTES)
    {
        bool  b_null = false;
        Datum b_d = ExecEvalExpr(state->bound_estate, econtext, &b_null);
        Oid   b_etype = exprType((Node *) state->bound_estate->expr);
        Datum coerced = (Datum) 0;

        if (b_null)
        {
            /* SQL `col < NULL` / `col > NULL` is always UNKNOWN (0 rows) */
            state->scan_empty = true;
            return;
        }

        if (ambit_coerce_datum_for_col(b_d, b_etype, state->bound_typid, &coerced))
        {
            uint8 b_bytes[AMBIT_CKEY_SORT_BYTES];
            int   b_pos = state->prefix_len;
            bool  b_trunc = false;
            bool  eff_upper_in_idx;

            memset(b_bytes, 0, AMBIT_CKEY_SORT_BYTES);
            if (b_pos > 0)
                memcpy(b_bytes, state->prefix_bytes, b_pos);

            ambit_encode_single_col_sort(coerced, false,
                                         state->bound_typid,
                                         state->bound_collid,
                                         state->bound_idx_desc,
                                         state->bound_idx_nulls_first,
                                         b_bytes, &b_pos, &b_trunc, NULL);

            /*
             * Determine whether this bound caps index bytes from above or below:
             *   - Index ASC (desc=false): SQL LE -> index bytes <= b_bytes (upper); SQL GE -> lower
             *   - Index DESC (desc=true): SQL LE -> index bytes >= b_bytes (lower); SQL GE -> upper
             * Non-null SQL inequalities also exclude NULLs (0x00 at prefix_len or 0xFF at prefix_len).
             */
            eff_upper_in_idx = (state->bound_kind == AMBIT_BOUND_LE)
                                   ? !state->bound_idx_desc
                                   : state->bound_idx_desc;

            if (eff_upper_in_idx)
            {
                /* low_bound = prefix || 0x80 || 0x00... (excludes 0x00 NULLS FIRST) */
                memset(state->low_bound, 0x00, AMBIT_CKEY_SORT_BYTES);
                if (state->prefix_len > 0)
                    memcpy(state->low_bound, state->prefix_bytes, state->prefix_len);
                state->low_bound[state->prefix_len] = 0x80;
                state->has_low_bound = true;

                /* high_bound = b_bytes[0..b_pos-1] || 0xFF... (inclusive superset even if truncated!) */
                memset(state->high_bound, 0xFF, AMBIT_CKEY_SORT_BYTES);
                memcpy(state->high_bound, b_bytes, b_pos);
                state->has_high_bound = true;
            }
            else
            {
                /* low_bound = b_bytes[0..b_pos-1] || 0x00... (inclusive superset even if truncated!) */
                memset(state->low_bound, 0x00, AMBIT_CKEY_SORT_BYTES);
                memcpy(state->low_bound, b_bytes, b_pos);
                state->has_low_bound = true;

                /* high_bound = prefix || 0x80 || 0xFF... (excludes 0xFF NULLS LAST) */
                memset(state->high_bound, 0xFF, AMBIT_CKEY_SORT_BYTES);
                if (state->prefix_len > 0)
                    memcpy(state->high_bound, state->prefix_bytes, state->prefix_len);
                state->high_bound[state->prefix_len] = 0x80;
                state->has_high_bound = true;
            }
        }
    }

    /* 4. Seed GiST root page into priority queue */
    if (RelationGetNumberOfBlocks(state->index_rel) > 0)
    {
        AmbitPQEntry root_ent;
        memset(&root_ent, 0, sizeof(root_ent));
        memset(root_ent.sort_bytes, state->reverse ? 0xFF : 0x00, AMBIT_CKEY_SORT_BYTES);
        root_ent.is_leaf = false;
        root_ent.blkno = GIST_ROOT_BLKNO;
        root_ent.parent_lsn = InvalidXLogRecPtr;
        ambit_pq_push(state, &root_ent);
    }
}

/* ============================================================================
 * GiST Page Expansion & Exact SortSupport Tie-Breaking
 * ============================================================================ */
static inline bool
ambit_internal_passes_pruning(const AmbitSubtreeScanState *state, const AmbitCKeyInternal *in)
{
    /* 1. Leading equality prefix overlap on [min_sort, max_sort] */
    if (state->prefix_len > 0)
    {
        if (memcmp(in->min_sort, state->prefix_bytes, state->prefix_len) > 0 ||
            memcmp(in->max_sort, state->prefix_bytes, state->prefix_len) < 0)
            return false;
    }

    /* 2. Conservative keyset/range bound overlap */
    if (state->has_low_bound &&
        memcmp(in->max_sort, state->low_bound, AMBIT_CKEY_SORT_BYTES) < 0)
        return false;
    if (state->has_high_bound &&
        memcmp(in->min_sort, state->high_bound, AMBIT_CKEY_SORT_BYTES) > 0)
        return false;

    /* 3. Authorization pruning */
    if (state->is_admin)
        return true;
    if (state->n_intervals == 0)
        return false;
    if (ambit_gist_prune_mode == AMBIT_PRUNE_SORT_ONLY)
        return true;

    if (in->max_tin < state->min_auth_tin || in->min_tin > state->max_auth_tin)
        return false;
    if (!ambit_range_overlaps_intervals(in->min_tin, in->max_tin,
                                        state->intervals, state->n_intervals))
        return false;

    if (ambit_gist_prune_mode == AMBIT_PRUNE_EULER_ONLY)
        return true;

    /* 4. 4,096-bit Ancestor-Only Bloom probe */
    if (state->use_bloom && !in->bloom_saturated)
    {
        uint32 s;
        bool   any_hit = false;

        for (s = 0; s < state->n_scopes; s++)
        {
            if (ambit_bloom_test(in->bloom, state->scope_tins[s]))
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

static inline bool
ambit_leaf_passes_pruning(const AmbitSubtreeScanState *state, const AmbitCKeyLeaf *leaf)
{
    if (state->prefix_len > 0 &&
        memcmp(leaf->sort_bytes, state->prefix_bytes, state->prefix_len) != 0)
        return false;

    if (state->has_low_bound &&
        memcmp(leaf->sort_bytes, state->low_bound, AMBIT_CKEY_SORT_BYTES) < 0)
        return false;
    if (state->has_high_bound &&
        memcmp(leaf->sort_bytes, state->high_bound, AMBIT_CKEY_SORT_BYTES) > 0)
        return false;

    if (state->is_admin)
        return true;
    if (state->n_intervals == 0)
        return false;
    if (leaf->tin < state->min_auth_tin || leaf->tin > state->max_auth_tin)
        return false;

    return ambit_tin_in_intervals(leaf->tin, state->intervals, state->n_intervals);
}

static void
ambit_expand_gist_page(AmbitSubtreeScanState *state, BlockNumber blkno, XLogRecPtr parent_lsn)
{
    BlockNumber cur_blk = blkno;

    while (cur_blk != InvalidBlockNumber)
    {
        Buffer         buf;
        Page           page;
        GISTPageOpaque opaque;
        BlockNumber    next_right = InvalidBlockNumber;
        XLogRecPtr     my_lsn;
        OffsetNumber   maxoff;
        OffsetNumber   off;
        bool           is_leaf_page;

        CHECK_FOR_INTERRUPTS();

        buf = ReadBuffer(state->index_rel, cur_blk);
        LockBuffer(buf, GIST_SHARE);
        gistcheckpage(state->index_rel, buf);
        page = BufferGetPage(buf);
        opaque = GistPageGetOpaque(page);
        my_lsn = BufferGetLSNAtomic(buf);

        /* Follow concurrent split right-links if page split after parent was read */
        if (!XLogRecPtrIsInvalid(parent_lsn) &&
            opaque->rightlink != InvalidBlockNumber &&
            (GistFollowRight(page) || parent_lsn < GistPageGetNSN(page)))
        {
            next_right = opaque->rightlink;
        }

        if (!GistPageIsDeleted(page))
        {
            is_leaf_page = GistPageIsLeaf(page);
            maxoff = PageGetMaxOffsetNumber(page);

            for (off = FirstOffsetNumber; off <= maxoff; off = OffsetNumberNext(off))
            {
                ItemId          iid = PageGetItemId(page, off);
                IndexTuple      itup;
                bool            isnull = false;
                Datum           d;
                AmbitCKeyHeader *hdr;

                if (!ItemIdIsUsed(iid) || ItemIdIsDead(iid))
                    continue;

                itup = (IndexTuple) PageGetItem(page, iid);
                d = index_getattr(itup, 1, RelationGetDescr(state->index_rel), &isnull);
                if (isnull)
                    continue;

                hdr = (AmbitCKeyHeader *) PG_DETOAST_DATUM(d);

                if (is_leaf_page)
                {
                    const AmbitCKeyLeaf *leaf = (const AmbitCKeyLeaf *) hdr;
                    if (ambit_leaf_passes_pruning(state, leaf))
                    {
                        AmbitPQEntry ent;
                        memcpy(ent.sort_bytes, leaf->sort_bytes, AMBIT_CKEY_SORT_BYTES);
                        ent.is_leaf = true;
                        ent.sort_truncated = ((leaf->flags & AMBIT_CKEY_SORT_TRUNCATED) != 0);
                        ent.blkno = InvalidBlockNumber;
                        ent.parent_lsn = InvalidXLogRecPtr;
                        ent.heap_tid = itup->t_tid;
                        ambit_pq_push(state, &ent);
                    }
                }
                else
                {
                    const AmbitCKeyInternal *in = (const AmbitCKeyInternal *) hdr;
                    if (ambit_internal_passes_pruning(state, in))
                    {
                        AmbitPQEntry ent;
                        memcpy(ent.sort_bytes,
                               state->reverse ? in->max_sort : in->min_sort,
                               AMBIT_CKEY_SORT_BYTES);
                        ent.is_leaf = false;
                        ent.sort_truncated = false;
                        ent.blkno = ItemPointerGetBlockNumber(&itup->t_tid);
                        ent.parent_lsn = my_lsn;
                        ItemPointerSetInvalid(&ent.heap_tid);
                        ambit_pq_push(state, &ent);
                    }
                }

                if ((Pointer) hdr != DatumGetPointer(d))
                    pfree(hdr);
            }
        }

        UnlockReleaseBuffer(buf);
        cur_blk = next_right;
    }
}

static int
ambit_tie_tuple_cmp(const void *a, const void *b, void *arg)
{
    AmbitSubtreeScanState *state = (AmbitSubtreeScanState *) arg;
    MinimalTuple           ma = *(const MinimalTuple *) a;
    MinimalTuple           mb = *(const MinimalTuple *) b;
    int                    k;

    ExecStoreMinimalTuple(ma, state->cmp_slot1, false);
    ExecStoreMinimalTuple(mb, state->cmp_slot2, false);

    for (k = 0; k < state->n_sort_cols; k++)
    {
        bool  n1 = false, n2 = false;
        Datum d1 = slot_getattr(state->cmp_slot1, state->ssup[k].ssup_attno, &n1);
        Datum d2 = slot_getattr(state->cmp_slot2, state->ssup[k].ssup_attno, &n2);
        int   c = ApplySortComparator(d1, n1, d2, n2, &state->ssup[k]);

        if (c != 0)
            return c;
    }
    return 0;
}

static void
ambit_append_tie_tuple(AmbitSubtreeScanState *state, TupleTableSlot *slot)
{
    MemoryContext oldcxt = MemoryContextSwitchTo(state->scan_cxt);

    if (state->tie_count >= state->tie_cap)
    {
        int new_cap = (state->tie_cap == 0) ? 8 : (state->tie_cap * 2);
        if (state->tie_tuples == NULL)
            state->tie_tuples = (MinimalTuple *) palloc(sizeof(MinimalTuple) * new_cap);
        else
            state->tie_tuples = (MinimalTuple *) repalloc(state->tie_tuples, sizeof(MinimalTuple) * new_cap);
        state->tie_cap = new_cap;
    }

    state->tie_tuples[state->tie_count++] = ExecCopySlotMinimalTuple(slot);
    MemoryContextSwitchTo(oldcxt);
}

static TupleTableSlot *
ambit_subtree_next(CustomScanState *node)
{
    AmbitSubtreeScanState *state = (AmbitSubtreeScanState *) node;
    EState                *estate = node->ss.ps.state;
    TupleTableSlot        *slot = node->ss.ss_ScanTupleSlot;

    if (!state->scan_initialized)
        ambit_prepare_scan_state(state);

    if (state->scan_empty)
    {
        ExecClearTuple(slot);
        return slot;
    }

    for (;;)
    {
        AmbitPQEntry top;
        bool         has_tied_peers;

        /* 1. Drain buffered tie-broken tuples first */
        if (state->tie_pos < state->tie_count)
        {
            MinimalTuple mtup = state->tie_tuples[state->tie_pos++];
            ExecStoreMinimalTuple(mtup, state->cmp_slot1, false);
            ExecCopySlot(slot, state->cmp_slot1);
            ExecMaterializeSlot(slot);
            ExecClearTuple(state->cmp_slot1);
            return slot;
        }
        if (state->tie_count > 0)
        {
            int t;
            for (t = 0; t < state->tie_count; t++)
                pfree(state->tie_tuples[t]);
            state->tie_count = 0;
            state->tie_pos = 0;
        }

        /* 2. Continue an in-progress HOT chain from a previous single leaf */
        if (state->hot_active)
        {
            bool all_dead = false;
            if (table_index_fetch_tuple(state->index_fetch,
                                        &state->hot_tid,
                                        estate->es_snapshot,
                                        state->fetch_slot,
                                        &state->hot_call_again,
                                        &all_dead))
            {
                if (!state->hot_call_again)
                    state->hot_active = false;
                ExecCopySlot(slot, state->fetch_slot);
                ExecMaterializeSlot(slot);
                ExecClearTuple(state->fetch_slot);
                return slot;
            }
            ExecClearTuple(state->fetch_slot);
            state->hot_active = false;
        }

        /* 3. Pop next entry from GiST priority queue */
        if (!ambit_pq_pop(state, &top))
        {
            ExecClearTuple(slot);
            return slot;
        }

        if (!top.is_leaf)
        {
            ambit_expand_gist_page(state, top.blkno, top.parent_lsn);
            continue;
        }

        /*
         * Because internal pages beat leaves on equal sort_bytes, every reachable
         * leaf in the entire GiST index sharing top.sort_bytes is ALREADY at the
         * top of state->pq as a leaf entry!
         */
        has_tied_peers = (state->pq_len > 0 &&
                          state->pq[0].is_leaf &&
                          memcmp(state->pq[0].sort_bytes, top.sort_bytes, AMBIT_CKEY_SORT_BYTES) == 0);

        if (!has_tied_peers)
        {
            bool all_dead = false;
            state->hot_tid = top.heap_tid;
            state->hot_call_again = false;

            if (table_index_fetch_tuple(state->index_fetch,
                                        &state->hot_tid,
                                        estate->es_snapshot,
                                        state->fetch_slot,
                                        &state->hot_call_again,
                                        &all_dead))
            {
                state->hot_active = state->hot_call_again;
                ExecCopySlot(slot, state->fetch_slot);
                ExecMaterializeSlot(slot);
                ExecClearTuple(state->fetch_slot);
                return slot;
            }
            ExecClearTuple(state->fetch_slot);
            state->hot_active = false;
            continue;
        }

        /*
         * Multiple leaves tied on 64-byte sort_bytes (e.g. >64-byte shared string
         * prefix with AMBIT_CKEY_SORT_TRUNCATED, numeric precision tie, or duplicate
         * key): collect all tied visible tuples and sort them via SortSupport!
         */
        {
            AmbitPQEntry cur_leaf = top;

            for (;;)
            {
                ItemPointerData tid = cur_leaf.heap_tid;
                bool            call_again = false;
                bool            all_dead = false;

                while (table_index_fetch_tuple(state->index_fetch,
                                               &tid,
                                               estate->es_snapshot,
                                               state->fetch_slot,
                                               &call_again,
                                               &all_dead))
                {
                    ambit_append_tie_tuple(state, state->fetch_slot);
                    ExecClearTuple(state->fetch_slot);
                    if (!call_again)
                        break;
                }
                ExecClearTuple(state->fetch_slot);

                if (state->pq_len > 0 &&
                    state->pq[0].is_leaf &&
                    memcmp(state->pq[0].sort_bytes, top.sort_bytes, AMBIT_CKEY_SORT_BYTES) == 0)
                {
                    ambit_pq_pop(state, &cur_leaf);
                }
                else
                {
                    break;
                }
            }

            ExecClearTuple(slot);

            if (state->tie_count >= 2)
            {
                if (!state->ssup_ready)
                {
                    int k;
                    for (k = 0; k < state->n_sort_cols; k++)
                    {
                        memset(&state->ssup[k], 0, sizeof(SortSupportData));
                        state->ssup[k].ssup_cxt = CurrentMemoryContext;
                        state->ssup[k].ssup_collation = state->sort_collations[k];
                        state->ssup[k].ssup_nulls_first = state->sort_nulls_first[k];
                        state->ssup[k].ssup_attno = state->sort_attnums[k];
                        state->ssup[k].abbreviate = false;
                        PrepareSortSupportFromOrderingOp(state->sort_opnos[k], &state->ssup[k]);
                    }
                    state->ssup_ready = true;
                }

                qsort_arg(state->tie_tuples,
                          (size_t) state->tie_count,
                          sizeof(MinimalTuple),
                          ambit_tie_tuple_cmp,
                          state);
            }
        }
    }
}

static bool
ambit_subtree_recheck(CustomScanState *node, TupleTableSlot *slot)
{
    return true;
}

/* ============================================================================
 * CustomScan Executor Lifecycle Callbacks
 * ============================================================================ */
static void
ambit_begin_custom_scan(CustomScanState *node, EState *estate, int eflags)
{
    AmbitSubtreeScanState *state = (AmbitSubtreeScanState *) node;
    CustomScan            *cscan = (CustomScan *) node->ss.ps.plan;
    Relation               heap_rel = node->ss.ss_currentRelation;
    int                    eidx = 0;
    int                    i;

    if (node->ss.ps.ps_ExprContext == NULL)
        ExecAssignExprContext(estate, &node->ss.ps);

    state->perm_estate = ExecInitExpr((Expr *) list_nth(cscan->custom_exprs, eidx++), &node->ss.ps);
    if (state->auth_mode == AMBIT_SCAN_TRACK1_SINGLE ||
        state->auth_mode == AMBIT_SCAN_TRACK1_ARRAY)
        state->principal_estate = ExecInitExpr((Expr *) list_nth(cscan->custom_exprs, eidx++), &node->ss.ps);

    for (i = 0; i < state->n_eq_cols; i++)
        state->eq_estates[i] = ExecInitExpr((Expr *) list_nth(cscan->custom_exprs, eidx++), &node->ss.ps);

    if (state->bound_kind != AMBIT_BOUND_NONE && eidx < list_length(cscan->custom_exprs))
        state->bound_estate = ExecInitExpr((Expr *) list_nth(cscan->custom_exprs, eidx++), &node->ss.ps);

    state->index_rel = index_open(state->index_oid, AccessShareLock);
    state->index_fetch = table_index_fetch_begin(heap_rel);
    state->fetch_slot = table_slot_create(heap_rel, NULL);
    state->scan_cxt = AllocSetContextCreate(CurrentMemoryContext,
                                            "AmbitSubtreeIndexScan",
                                            ALLOCSET_DEFAULT_SIZES);
    state->cmp_slot1 = MakeSingleTupleTableSlot(RelationGetDescr(heap_rel), &TTSOpsMinimalTuple);
    state->cmp_slot2 = MakeSingleTupleTableSlot(RelationGetDescr(heap_rel), &TTSOpsMinimalTuple);
    state->ssup_ready = false;
    state->scan_initialized = false;
}

static TupleTableSlot *
ambit_exec_custom_scan(CustomScanState *node)
{
    return ExecScan(&node->ss,
                    (ExecScanAccessMtd) ambit_subtree_next,
                    (ExecScanRecheckMtd) ambit_subtree_recheck);
}

static void
ambit_rescan_custom_scan(CustomScanState *node)
{
    AmbitSubtreeScanState *state = (AmbitSubtreeScanState *) node;

    if (state->fetch_slot != NULL)
        ExecClearTuple(state->fetch_slot);
    if (state->index_fetch != NULL)
        table_index_fetch_reset(state->index_fetch);
    ExecScanReScan(&node->ss);
    state->scan_initialized = false;
}

static void
ambit_end_custom_scan(CustomScanState *node)
{
    AmbitSubtreeScanState *state = (AmbitSubtreeScanState *) node;

    if (state->fetch_slot != NULL)
    {
        ExecDropSingleTupleTableSlot(state->fetch_slot);
        state->fetch_slot = NULL;
    }
    if (state->cmp_slot1 != NULL)
    {
        ExecDropSingleTupleTableSlot(state->cmp_slot1);
        state->cmp_slot1 = NULL;
    }
    if (state->cmp_slot2 != NULL)
    {
        ExecDropSingleTupleTableSlot(state->cmp_slot2);
        state->cmp_slot2 = NULL;
    }
    if (state->index_fetch != NULL)
    {
        table_index_fetch_end(state->index_fetch);
        state->index_fetch = NULL;
    }
    if (state->index_rel != NULL)
    {
        index_close(state->index_rel, AccessShareLock);
        state->index_rel = NULL;
    }
    if (state->scan_cxt != NULL)
    {
        MemoryContextDelete(state->scan_cxt);
        state->scan_cxt = NULL;
    }
}

static void
ambit_explain_custom_scan(CustomScanState *node, List *ancestors, ExplainState *es)
{
    AmbitSubtreeScanState *state = (AmbitSubtreeScanState *) node;
    StringInfoData         buf;

    initStringInfo(&buf);
    if (state->source_btree_name[0] != '\0')
        appendStringInfo(&buf, "%s (source: %s, %s)",
                         state->index_name,
                         state->source_btree_name,
                         state->reverse ? "backward" : "forward");
    else
        appendStringInfo(&buf, "%s (%s)",
                         state->index_name,
                         state->reverse ? "backward" : "forward");

    ExplainPropertyText("AmbitIndex", buf.data, es);
    pfree(buf.data);
}

void
ambit_planner_init(void)
{
    RegisterCustomScanMethods(&ambit_subtree_scan_methods);

    prev_set_rel_pathlist = set_rel_pathlist_hook;
    set_rel_pathlist_hook = ambit_set_rel_pathlist;
}
