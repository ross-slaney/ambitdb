/*
 * Copyright (c) 2026 Genius Technology, Inc.
 * SPDX-License-Identifier: AGPL-3.0-only OR LicenseRef-AmbitDB-Commercial
 */
#include "ambit.h"

#include "access/genam.h"
#include "access/htup_details.h"
#include "access/stratnum.h"
#include "access/table.h"
#include "catalog/pg_collation.h"
#include "catalog/pg_type.h"
#include "commands/trigger.h"
#include "utils/array.h"
#include "utils/datum.h"
#include "utils/fmgroids.h"
#include "utils/hsearch.h"
#include "utils/lsyscache.h"
#include "utils/rel.h"
#include "utils/relcache.h"
#include "utils/snapmgr.h"

PG_FUNCTION_INFO_V1(ambit_create_resource);
PG_FUNCTION_INFO_V1(ambit_rebuild_euler_tree);
PG_FUNCTION_INFO_V1(ambit_can);
PG_FUNCTION_INFO_V1(ambit_can_self);
PG_FUNCTION_INFO_V1(ambit_accessible);
PG_FUNCTION_INFO_V1(ambit_visible);
PG_FUNCTION_INFO_V1(ambit_visible_any);
PG_FUNCTION_INFO_V1(ambit_allows);
PG_FUNCTION_INFO_V1(ambit_resources_trigger);

/* ============================================================================
 * Per-transaction AuthSet cache (keyed by xid, cid, principal, scope, perm, target_type)
 * ============================================================================ */
#define AMBIT_AUTH_CACHE_SLOTS 64

typedef struct AmbitAuthCacheEntry
{
    bool           valid;
    TransactionId  xid;
    CommandId      cid;
    bool           is_admin;
    char           principal_id[AMBIT_MAX_PRINCIPAL_LEN];
    char           allowed_scope[AMBIT_MAX_PRINCIPAL_LEN];
    char           permission_id[AMBIT_MAX_PRINCIPAL_LEN];
    char           target_type_hint[AMBIT_MAX_PRINCIPAL_LEN];
    uint32         n_intervals;
    uint32         n_scopes;
    AmbitInterval *intervals;
    uint64        *scope_tins;
} AmbitAuthCacheEntry;

static AmbitAuthCacheEntry g_auth_cache[AMBIT_AUTH_CACHE_SLOTS];
static int                 g_auth_cache_next = 0;

/* ============================================================================
 * Per-transaction tree write/ancestor caches (cleared on commit/abort/subxact/move)
 * ============================================================================ */
#define AMBIT_LOCK_NS_PARENT      1634558569
#define AMBIT_LOCK_NS_TREE        1634558570
#define AMBIT_ANC_CACHE_SLOTS     64
#define AMBIT_GAP_CACHE_SLOTS     16
#define AMBIT_TYPE_CACHE_SLOTS    16
#define AMBIT_RES_TIN_CACHE_SLOTS 256

typedef struct AmbitAncCacheEntry
{
    bool          valid;
    TransactionId xid;
    char          resource_id[AMBIT_MAX_PRINCIPAL_LEN];
    uint64        tin;
    int           n_anc;
    bool          truncated;
    uint64        anc_tins[AMBIT_MAX_ANCESTORS];
} AmbitAncCacheEntry;

typedef struct AmbitLastCreatedRes
{
    bool          valid;
    TransactionId xid;
    char          res_id[AMBIT_MAX_PRINCIPAL_LEN];
    char          parent_id[AMBIT_MAX_PRINCIPAL_LEN];
    bool          has_parent;
    uint64        tin;
} AmbitLastCreatedRes;

typedef struct AmbitParentGapCacheEntry
{
    bool          valid;
    TransactionId xid;
    char          parent_id[AMBIT_MAX_PRINCIPAL_LEN]; /* "" for NULL root */
    bool          has_parent;
    int64         p_tin;
    int64         p_tout;
    int64         max_tout;
    char          parent_type[AMBIT_MAX_PRINCIPAL_LEN];
} AmbitParentGapCacheEntry;

typedef struct AmbitTypeEdgeCacheEntry
{
    bool          valid;
    TransactionId xid;
    CommandId     cid;
    char          resource_type[AMBIT_MAX_PRINCIPAL_LEN];
    char          parent_type[AMBIT_MAX_PRINCIPAL_LEN];
    bool          is_leaf_type;
} AmbitTypeEdgeCacheEntry;

typedef struct AmbitResTinCacheEntry
{
    bool          valid;
    TransactionId xid;
    CommandId     cid;
    char          resource_id[AMBIT_MAX_PRINCIPAL_LEN];
    bool          found;
    uint64        tin;
} AmbitResTinCacheEntry;

static AmbitAncCacheEntry       g_anc_cache[AMBIT_ANC_CACHE_SLOTS];
static int                      g_anc_cache_next = 0;
static AmbitLastCreatedRes      g_last_created;
static AmbitParentGapCacheEntry g_gap_cache[AMBIT_GAP_CACHE_SLOTS];
static int                      g_gap_cache_next = 0;
static AmbitTypeEdgeCacheEntry  g_type_edge_cache[AMBIT_TYPE_CACHE_SLOTS];
static int                      g_type_edge_next = 0;
static AmbitResTinCacheEntry    g_res_tin_cache[AMBIT_RES_TIN_CACHE_SLOTS];
static int                      g_res_tin_next = 0;

static void
ambit_invalidate_tree_caches(void)
{
    memset(g_anc_cache, 0, sizeof(g_anc_cache));
    g_anc_cache_next = 0;
    memset(&g_last_created, 0, sizeof(g_last_created));
    memset(g_gap_cache, 0, sizeof(g_gap_cache));
    g_gap_cache_next = 0;
    memset(g_type_edge_cache, 0, sizeof(g_type_edge_cache));
    g_type_edge_next = 0;
    memset(g_res_tin_cache, 0, sizeof(g_res_tin_cache));
    g_res_tin_next = 0;
}

void
ambit_intervals_xact_reset(void)
{
    /* Memory allocated in TopTransactionContext is freed by Postgres at xact end */
    memset(g_auth_cache, 0, sizeof(g_auth_cache));
    g_auth_cache_next = 0;
    ambit_invalidate_tree_caches();
}

/* ============================================================================
 * Pure C Interval Algebra
 * ============================================================================ */
static int
cmp_uint64(const void *a, const void *b)
{
    uint64 ua = *(const uint64 *) a;
    uint64 ub = *(const uint64 *) b;

    if (ua < ub) return -1;
    if (ua > ub) return 1;
    return 0;
}

static uint32
ambit_u64_dedup_sorted(uint64 *vals, uint32 n)
{
    uint32 out = 0;
    uint32 i;

    if (n <= 1)
        return n;

    qsort(vals, n, sizeof(uint64), cmp_uint64);
    for (i = 0; i < n; i++)
    {
        if (out == 0 || vals[i] != vals[out - 1])
            vals[out++] = vals[i];
    }
    return out;
}

static int
cmp_interval(const void *a, const void *b)
{
    const AmbitInterval *ia = (const AmbitInterval *) a;
    const AmbitInterval *ib = (const AmbitInterval *) b;

    if (ia->lo < ib->lo) return -1;
    if (ia->lo > ib->lo) return 1;
    if (ia->hi > ib->hi) return -1; /* wider interval first on equal lo */
    if (ia->hi < ib->hi) return 1;
    return 0;
}

static uint32
ambit_intervals_merge_sorted(AmbitInterval *ivs, uint32 n)
{
    uint32 out = 0;
    uint32 i;

    if (n == 0)
        return 0;

    qsort(ivs, n, sizeof(AmbitInterval), cmp_interval);

    for (i = 0; i < n; i++)
    {
        if (ivs[i].lo > ivs[i].hi)
            continue;
        if (out == 0)
        {
            ivs[out++] = ivs[i];
        }
        else if (ivs[i].lo <= ivs[out - 1].hi + 1)
        {
            if (ivs[i].hi > ivs[out - 1].hi)
                ivs[out - 1].hi = ivs[i].hi;
        }
        else
        {
            ivs[out++] = ivs[i];
        }
    }
    return out;
}

/*
 * Exact interval set difference: out = G \ D
 * Both G and D must be sorted & disjoint.
 */
static AmbitInterval *
ambit_intervals_subtract(const AmbitInterval *G, uint32 nG,
                         const AmbitInterval *D, uint32 nD,
                         uint32 *out_n, MemoryContext mcxt)
{
    MemoryContext  oldcxt = MemoryContextSwitchTo(mcxt);
    uint32         cap = nG + nD + 4;
    AmbitInterval *res = (AmbitInterval *) palloc(sizeof(AmbitInterval) * cap);
    uint32         cnt = 0;
    uint32         ig = 0, id = 0;

    for (ig = 0; ig < nG; ig++)
    {
        uint64 cur_lo = G[ig].lo;
        uint64 cur_hi = G[ig].hi;

        /* Advance D past intervals completely before cur_lo */
        while (id < nD && D[id].hi < cur_lo)
            id++;

        {
            uint32 j = id;
            while (j < nD && D[j].lo <= cur_hi)
            {
                if (D[j].lo > cur_lo)
                {
                    if (cnt >= cap)
                    {
                        cap *= 2;
                        res = (AmbitInterval *) repalloc(res, sizeof(AmbitInterval) * cap);
                    }
                    res[cnt].lo = cur_lo;
                    res[cnt].hi = D[j].lo - 1;
                    cnt++;
                }
                if (D[j].hi >= cur_hi)
                {
                    cur_lo = cur_hi + 1;
                    break;
                }
                cur_lo = D[j].hi + 1;
                j++;
            }
        }

        if (cur_lo <= cur_hi)
        {
            if (cnt >= cap)
            {
                cap *= 2;
                res = (AmbitInterval *) repalloc(res, sizeof(AmbitInterval) * cap);
            }
            res[cnt].lo = cur_lo;
            res[cnt].hi = cur_hi;
            cnt++;
        }
    }

    MemoryContextSwitchTo(oldcxt);
    *out_n = cnt;
    return res;
}

bool
ambit_tin_in_intervals(uint64 tin, const AmbitInterval *ivs, uint32 n)
{
    uint32 lo = 0, hi = n;

    while (lo < hi)
    {
        uint32 mid = lo + ((hi - lo) >> 1);
        if (tin < ivs[mid].lo)
            hi = mid;
        else if (tin > ivs[mid].hi)
            lo = mid + 1;
        else
            return true;
    }
    return false;
}

bool
ambit_range_overlaps_intervals(uint64 rlo, uint64 rhi,
                               const AmbitInterval *ivs, uint32 n)
{
    uint32 lo = 0, hi = n;

    if (n == 0 || rlo > rhi)
        return false;

    /* Find first interval with ivs[mid].hi >= rlo */
    while (lo < hi)
    {
        uint32 mid = lo + ((hi - lo) >> 1);
        if (ivs[mid].hi < rlo)
            lo = mid + 1;
        else
            hi = mid;
    }

    return (lo < n && ivs[lo].lo <= rhi);
}

/* ============================================================================
 * Effective Auth Set Computation (G ∩ Scope) \ D
 * ============================================================================ */
void
ambit_compute_auth_set(const char *principal_id,
                       bool is_admin,
                       const char *allowed_scope,
                       const char *permission_id,
                       AmbitAuthSet *out_set)
{
    ambit_compute_auth_set_ext(principal_id, is_admin, allowed_scope,
                               permission_id, NULL, out_set);
}

void
ambit_compute_auth_set_ext(const char *principal_id,
                           bool is_admin,
                           const char *allowed_scope,
                           const char *permission_id,
                           const char *target_type_hint,
                           AmbitAuthSet *out_set)
{
    TransactionId cur_xid = GetTopTransactionIdIfAny();
    CommandId     cur_cid = GetCurrentCommandId(false);
    const char   *scope_key = (allowed_scope != NULL) ? allowed_scope : "";
    const char   *hint_key = (target_type_hint != NULL) ? target_type_hint : "";
    int           i;
    AmbitSysCtx   sys_ctx;
    AmbitInterval *final_ivs = NULL;
    uint32        n_final = 0;
    uint64       *final_scopes = NULL;
    uint32        n_scopes = 0;

    if (is_admin)
    {
        AmbitInterval *admin_iv = (AmbitInterval *) MemoryContextAlloc(
            TopTransactionContext, sizeof(AmbitInterval));
        admin_iv[0].lo = 1;
        admin_iv[0].hi = (uint64) AMBIT_MAX_TIN;
        out_set->is_admin = true;
        out_set->n_intervals = 1;
        out_set->n_scopes = 0;
        out_set->intervals = admin_iv;
        out_set->scope_tins = NULL;
        return;
    }

    if (principal_id == NULL || principal_id[0] == '\0' ||
        permission_id == NULL || permission_id[0] == '\0')
    {
        out_set->is_admin = false;
        out_set->n_intervals = 0;
        out_set->n_scopes = 0;
        out_set->intervals = NULL;
        out_set->scope_tins = NULL;
        return;
    }

    /* Check per-command cache */
    for (i = 0; i < AMBIT_AUTH_CACHE_SLOTS; i++)
    {
        AmbitAuthCacheEntry *e = &g_auth_cache[i];
        if (e->valid &&
            e->xid == cur_xid &&
            e->cid == cur_cid &&
            !e->is_admin &&
            strcmp(e->principal_id, principal_id) == 0 &&
            strcmp(e->allowed_scope, scope_key) == 0 &&
            strcmp(e->permission_id, permission_id) == 0 &&
            strcmp(e->target_type_hint, hint_key) == 0)
        {
            out_set->is_admin = false;
            out_set->n_intervals = e->n_intervals;
            out_set->n_scopes = e->n_scopes;
            out_set->intervals = e->intervals;
            out_set->scope_tins = e->scope_tins;
            return;
        }
    }

    ambit_sys_enter(&sys_ctx);
    PG_TRY();
    {
        int           ret;
        uint64        nG = 0;
        AmbitInterval *G = NULL;
        uint64       *scopes = NULL;
        uint32        sc_cnt = 0;
        bool          scope_empty = false;
        uint64        scope_lo = 1, scope_hi = (uint64) AMBIT_MAX_TIN;
        char          scope_res_type[AMBIT_MAX_PRINCIPAL_LEN] = {0};
        bool          scope_has_parent = false;
        uint64        scope_parent_tin = 0;
        bool          has_scope = (scope_key[0] != '\0');
        char          target_type[AMBIT_MAX_PRINCIPAL_LEN] = {0};
        bool          has_target_type = false;
        bool          target_is_leaf_type = false;

        if (SPI_connect() != SPI_OK_CONNECT)
            elog(ERROR, "ambit: SPI_connect failed in compute_auth_set");

        /* Optional db_roles allowed_scope_resource_id (including type & parent_tin for ancestor-only Bloom) */
        if (has_scope)
        {
            Oid   stypes[1] = {TEXTOID};
            Datum svals[1] = {CStringGetTextDatum(scope_key)};
            char  snulls[1] = {' '};

            ret = SPI_execute_with_args(
                "SELECT r.tin, r.tout, r.is_active, r.resource_type, pr.tin "
                "FROM ambit.resources r "
                "LEFT JOIN ambit.resources pr ON pr.id = r.parent_id "
                "WHERE r.id = $1",
                1, stypes, svals, snulls, false, 1);
            if (ret != SPI_OK_SELECT || SPI_processed != 1)
            {
                scope_empty = true;
            }
            else
            {
                bool isnull;
                bool active = DatumGetBool(
                    SPI_getbinval(SPI_tuptable->vals[0], SPI_tuptable->tupdesc, 3, &isnull));
                if (isnull || !active)
                {
                    scope_empty = true;
                }
                else
                {
                    Datum d;
                    scope_lo = (uint64) DatumGetInt64(
                        SPI_getbinval(SPI_tuptable->vals[0], SPI_tuptable->tupdesc, 1, &isnull));
                    scope_hi = (uint64) DatumGetInt64(
                        SPI_getbinval(SPI_tuptable->vals[0], SPI_tuptable->tupdesc, 2, &isnull));
                    d = SPI_getbinval(SPI_tuptable->vals[0], SPI_tuptable->tupdesc, 4, &isnull);
                    if (!isnull)
                    {
                        char *s = TextDatumGetCString(d);
                        strlcpy(scope_res_type, s, sizeof(scope_res_type));
                        pfree(s);
                    }
                    d = SPI_getbinval(SPI_tuptable->vals[0], SPI_tuptable->tupdesc, 5, &isnull);
                    if (!isnull)
                    {
                        scope_has_parent = true;
                        scope_parent_tin = (uint64) DatumGetInt64(d);
                    }
                }
            }
        }

        if (!scope_empty)
        {
            Oid   ptypes[1] = {TEXTOID};
            Datum pvals[1] = {CStringGetTextDatum(permission_id)};
            char  pnulls[1] = {' '};
            Oid   etypes[1] = {TEXTOID};
            Datum evals[1] = {CStringGetTextDatum(principal_id)};
            char  enulls[1] = {' '};
            bool  eff_isnull = true;
            Datum eff_arr = (Datum) 0;

            Oid   ambit_nsp = get_namespace_oid("ambit", true);
            Oid   princ_relid = OidIsValid(ambit_nsp) ? get_relname_relid("principals", ambit_nsp) : InvalidOid;
            bool  has_expires_col = (OidIsValid(princ_relid) && get_attnum(princ_relid, "expires_at") != InvalidAttrNumber);

            /* Resolve target resource_type for permission_id (for exact ancestor-only Bloom probes) */
            if (hint_key[0] != '\0')
            {
                Oid   htypes[1] = {TEXTOID};
                Datum hvals[1] = {CStringGetTextDatum(hint_key)};
                char  hnulls[1] = {' '};

                strlcpy(target_type, hint_key, sizeof(target_type));
                has_target_type = true;

                ret = SPI_execute_with_args(
                    "SELECT NOT EXISTS (SELECT 1 FROM ambit.resource_types child "
                    "                   WHERE $1 = ANY(child.allowed_parents))",
                    1, htypes, hvals, hnulls, true, 1);
                if (ret == SPI_OK_SELECT && SPI_processed == 1)
                {
                    bool isnull;
                    target_is_leaf_type = DatumGetBool(
                        SPI_getbinval(SPI_tuptable->vals[0], SPI_tuptable->tupdesc, 1, &isnull));
                }
            }
            else
            {
                ret = SPI_execute_with_args(
                    "SELECT p.resource_type, "
                    "       CASE WHEN p.resource_type IS NULL THEN false "
                    "            ELSE NOT EXISTS (SELECT 1 FROM ambit.resource_types child "
                    "                             WHERE p.resource_type = ANY(child.allowed_parents)) END "
                    "FROM ambit.permissions p WHERE p.id = $1",
                    1, ptypes, pvals, pnulls, true, 1);
                if (ret == SPI_OK_SELECT && SPI_processed == 1)
                {
                    bool  isnull;
                    Datum d = SPI_getbinval(SPI_tuptable->vals[0], SPI_tuptable->tupdesc, 1, &isnull);
                    if (!isnull)
                    {
                        char *s = TextDatumGetCString(d);
                        strlcpy(target_type, s, sizeof(target_type));
                        pfree(s);
                        has_target_type = (target_type[0] != '\0');
                        target_is_leaf_type = DatumGetBool(
                            SPI_getbinval(SPI_tuptable->vals[0], SPI_tuptable->tupdesc, 2, &isnull));
                    }
                }

                if (!has_target_type)
                {
                    ret = SPI_execute_with_args(
                        "SELECT tp.resource_type, "
                        "       NOT EXISTS (SELECT 1 FROM ambit.resource_types child "
                        "                   WHERE tp.resource_type = ANY(child.allowed_parents)) "
                        "FROM (SELECT DISTINCT resource_type FROM ambit.table_policies "
                        "      WHERE select_permission = $1) tp",
                        1, ptypes, pvals, pnulls, true, 2);
                    if (ret == SPI_OK_SELECT && SPI_processed == 1)
                    {
                        bool  isnull;
                        Datum d = SPI_getbinval(SPI_tuptable->vals[0], SPI_tuptable->tupdesc, 1, &isnull);
                        if (!isnull)
                        {
                            char *s = TextDatumGetCString(d);
                            strlcpy(target_type, s, sizeof(target_type));
                            pfree(s);
                            has_target_type = (target_type[0] != '\0');
                            target_is_leaf_type = DatumGetBool(
                                SPI_getbinval(SPI_tuptable->vals[0], SPI_tuptable->tupdesc, 2, &isnull));
                        }
                    }
                }
            }

            /* Step 1: materialize active non-expired subject + group array */
            if (has_expires_col)
            {
                ret = SPI_execute_with_args(
                    "WITH RECURSIVE eff_subjects(id) AS ("
                    "  SELECT p.id FROM ambit.principals p "
                    "  WHERE p.id = $1 AND p.is_active "
                    "    AND (p.expires_at IS NULL OR p.expires_at > pg_catalog.now()) "
                    "  UNION "
                    "  SELECT gm.group_id "
                    "  FROM ambit.group_members gm "
                    "  JOIN eff_subjects es ON es.id = gm.member_id "
                    "  JOIN ambit.principals gp ON gp.id = gm.group_id AND gp.is_active "
                    "    AND (gp.expires_at IS NULL OR gp.expires_at > pg_catalog.now())"
                    ") "
                    "SELECT pg_catalog.array_agg(id) FROM eff_subjects",
                    1, etypes, evals, enulls, false, 1);
            }
            else
            {
                ret = SPI_execute_with_args(
                    "WITH RECURSIVE eff_subjects(id) AS ("
                    "  SELECT p.id FROM ambit.principals p WHERE p.id = $1 AND p.is_active "
                    "  UNION "
                    "  SELECT gm.group_id "
                    "  FROM ambit.group_members gm "
                    "  JOIN eff_subjects es ON es.id = gm.member_id "
                    "  JOIN ambit.principals gp ON gp.id = gm.group_id AND gp.is_active"
                    ") "
                    "SELECT pg_catalog.array_agg(id) FROM eff_subjects",
                    1, etypes, evals, enulls, false, 1);
            }

            if (ret != SPI_OK_SELECT)
                elog(ERROR, "ambit: failed to resolve effective subjects");

            if (SPI_processed == 1)
            {
                eff_arr = SPI_getbinval(SPI_tuptable->vals[0], SPI_tuptable->tupdesc, 1, &eff_isnull);
                if (!eff_isnull)
                    eff_arr = PointerGetDatum(PG_DETOAST_DATUM_COPY(eff_arr));
            }

            if (!eff_isnull)
            {
                Oid   gtypes[2] = {TEXTARRAYOID, TEXTOID};
                Datum gvals[2] = {eff_arr, CStringGetTextDatum(permission_id)};
                char  gnulls[2] = {' ', ' '};

                /* Step 2: indexed lookup on ambit.grants -> ambit.resources + parent_tin */
                ret = SPI_execute_with_args(
                    "SELECT r.tin, r.tout, r.resource_type, pr.tin "
                    "FROM ambit.grants g "
                    "JOIN ambit.role_permissions rp "
                    "  ON rp.role_id = g.role_id AND rp.permission_id = $2 "
                    "JOIN ambit.resources r ON r.id = g.resource_id "
                    "LEFT JOIN ambit.resources pr ON pr.id = r.parent_id "
                    "WHERE g.subject_id = ANY($1) "
                    "  AND (g.valid_from IS NULL OR g.valid_from <= pg_catalog.now()) "
                    "  AND (g.valid_until IS NULL OR g.valid_until > pg_catalog.now()) "
                    "ORDER BY r.tin ASC, r.tout DESC",
                    2, gtypes, gvals, gnulls, false, 0);

                if (ret != SPI_OK_SELECT)
                    elog(ERROR, "ambit: failed to compute active grants");
            }
            else
            {
                SPI_processed = 0;
            }

            if (SPI_processed > 0)
            {
                uint64 row;
                uint32 kept = 0;

                G = (AmbitInterval *) palloc(sizeof(AmbitInterval) * SPI_processed);
                scopes = (uint64 *) palloc(sizeof(uint64) * (SPI_processed * 2 + 2));

                for (row = 0; row < SPI_processed; row++)
                {
                    bool   isnull;
                    uint64 t_in = (uint64) DatumGetInt64(
                        SPI_getbinval(SPI_tuptable->vals[row], SPI_tuptable->tupdesc, 1, &isnull));
                    uint64 t_out = (uint64) DatumGetInt64(
                        SPI_getbinval(SPI_tuptable->vals[row], SPI_tuptable->tupdesc, 2, &isnull));
                    Datum  d_type = SPI_getbinval(SPI_tuptable->vals[row], SPI_tuptable->tupdesc, 3, &isnull);
                    char  *r_type_str = isnull ? NULL : TextDatumGetCString(d_type);
                    bool   pt_isnull = true;
                    Datum  d_ptin = SPI_getbinval(SPI_tuptable->vals[row], SPI_tuptable->tupdesc, 4, &pt_isnull);
                    bool   eff_has_parent = !pt_isnull;
                    uint64 eff_parent_tin = eff_has_parent ? (uint64) DatumGetInt64(d_ptin) : 0;
                    const char *eff_type = r_type_str ? r_type_str : "";

                    if (has_scope)
                    {
                        /* Intersect with allowed_scope */
                        if (t_out < scope_lo || t_in > scope_hi)
                        {
                            if (r_type_str) pfree(r_type_str);
                            continue;
                        }
                        if (t_in < scope_lo)
                        {
                            t_in = scope_lo;
                            eff_type = scope_res_type;
                            eff_has_parent = scope_has_parent;
                            eff_parent_tin = scope_parent_tin;
                        }
                        if (t_out > scope_hi)
                            t_out = scope_hi;
                    }

                    /* Skip nested redundant grants (already sorted by tin ASC, tout DESC) */
                    if (kept > 0 && t_out <= G[kept - 1].hi)
                    {
                        if (r_type_str) pfree(r_type_str);
                        continue;
                    }

                    G[kept].lo = t_in;
                    G[kept].hi = t_out;

                    /*
                     * Derive exact zero-false-negative ancestor-only Bloom probe(s):
                     *  - Strict ancestor type (eff_type != target_type): probe t_in only
                     *  - Same type as target & strict leaf type: probe parent_tin (or t_in if root)
                     *  - Same type & non-leaf (self-referential) or unknown type: probe both
                     */
                    if (has_target_type && strcmp(eff_type, target_type) != 0)
                    {
                        scopes[sc_cnt++] = t_in;
                    }
                    else if (has_target_type && target_is_leaf_type)
                    {
                        scopes[sc_cnt++] = eff_has_parent ? eff_parent_tin : t_in;
                    }
                    else
                    {
                        scopes[sc_cnt++] = t_in;
                        if (eff_has_parent)
                            scopes[sc_cnt++] = eff_parent_tin;
                    }

                    if (r_type_str) pfree(r_type_str);
                    kept++;
                }

                nG = kept;
                sc_cnt = ambit_u64_dedup_sorted(scopes, sc_cnt);
            }
        }

        if (nG > 0)
        {
            /* Fetch any deactivated resources overlapping [G[0].lo, G[nG-1].hi] */
            Oid           dtypes[2] = {INT8OID, INT8OID};
            Datum         dvals[2];
            char          dnulls[2] = {' ', ' '};
            AmbitInterval *D = NULL;
            uint32        nD = 0;

            /* First merge G for interval arithmetic (note: minimal scope_tins already recorded!) */
            uint32 mergedG = ambit_intervals_merge_sorted(G, (uint32) nG);

            dvals[0] = Int64GetDatum((int64) G[0].lo);
            dvals[1] = Int64GetDatum((int64) G[mergedG - 1].hi);

            ret = SPI_execute_with_args(
                "SELECT d.tin, d.tout "
                "FROM ambit.resources d "
                "WHERE NOT d.is_active "
                "  AND d.tout >= $1 "
                "  AND d.tin  <= $2 "
                "ORDER BY d.tin ASC, d.tout DESC",
                2, dtypes, dvals, dnulls, false, 0);

            if (ret != SPI_OK_SELECT)
                elog(ERROR, "ambit: failed to fetch inactive resources");

            if (SPI_processed > 0)
            {
                uint64 row;
                D = (AmbitInterval *) palloc(sizeof(AmbitInterval) * SPI_processed);
                for (row = 0; row < SPI_processed; row++)
                {
                    bool isnull;
                    D[row].lo = (uint64) DatumGetInt64(
                        SPI_getbinval(SPI_tuptable->vals[row], SPI_tuptable->tupdesc, 1, &isnull));
                    D[row].hi = (uint64) DatumGetInt64(
                        SPI_getbinval(SPI_tuptable->vals[row], SPI_tuptable->tupdesc, 2, &isnull));
                }
                nD = ambit_intervals_merge_sorted(D, (uint32) SPI_processed);
            }

            if (nD > 0)
            {
                final_ivs = ambit_intervals_subtract(G, mergedG, D, nD,
                                                     &n_final, TopTransactionContext);
            }
            else
            {
                final_ivs = (AmbitInterval *) MemoryContextAlloc(
                    TopTransactionContext, sizeof(AmbitInterval) * mergedG);
                memcpy(final_ivs, G, sizeof(AmbitInterval) * mergedG);
                n_final = mergedG;
            }

            if (n_final > 0 && sc_cnt > 0 && sc_cnt <= AMBIT_MAX_BLOOM_SCOPES)
            {
                final_scopes = (uint64 *) MemoryContextAlloc(
                    TopTransactionContext, sizeof(uint64) * sc_cnt);
                memcpy(final_scopes, scopes, sizeof(uint64) * sc_cnt);
                n_scopes = sc_cnt;
            }
        }

        SPI_finish();
    }
    PG_FINALLY();
    {
        ambit_sys_exit(&sys_ctx);
    }
    PG_END_TRY();

    /* Save in per-command cache */
    {
        AmbitAuthCacheEntry *slot = &g_auth_cache[g_auth_cache_next];
        g_auth_cache_next = (g_auth_cache_next + 1) % AMBIT_AUTH_CACHE_SLOTS;

        slot->valid = true;
        slot->xid = cur_xid;
        slot->cid = cur_cid;
        slot->is_admin = false;
        strlcpy(slot->principal_id, principal_id, sizeof(slot->principal_id));
        strlcpy(slot->allowed_scope, scope_key, sizeof(slot->allowed_scope));
        strlcpy(slot->permission_id, permission_id, sizeof(slot->permission_id));
        strlcpy(slot->target_type_hint, hint_key, sizeof(slot->target_type_hint));
        slot->n_intervals = n_final;
        slot->n_scopes = n_scopes;
        slot->intervals = final_ivs;
        slot->scope_tins = final_scopes;
    }

    out_set->is_admin = false;
    out_set->n_intervals = n_final;
    out_set->n_scopes = n_scopes;
    out_set->intervals = final_ivs;
    out_set->scope_tins = final_scopes;
}

/* ============================================================================
 * Fast Resource tin Lookup Helpers (for automatic _ambit_tin RLS column)
 * ============================================================================ */
bool
ambit_get_last_created_tin(const char *res_id, uint64 *out_tin)
{
    TransactionId cur_xid = GetTopTransactionIdIfAny();

    if (res_id == NULL || out_tin == NULL)
        return false;

    if (g_last_created.valid && g_last_created.xid == cur_xid &&
        strcmp(g_last_created.res_id, res_id) == 0)
    {
        *out_tin = g_last_created.tin;
        return true;
    }
    return false;
}

bool
ambit_lookup_resource_tin(const char *res_id, uint64 *out_tin)
{
    TransactionId cur_xid = GetTopTransactionIdIfAny();
    CommandId     cur_cid = GetCurrentCommandId(false);
    AmbitSysCtx   sys_ctx;
    bool          found = false;
    uint64        res_tin = 0;
    int           i;

    if (res_id == NULL || res_id[0] == '\0' || out_tin == NULL)
        return false;

    if (ambit_get_last_created_tin(res_id, out_tin))
        return true;

    for (i = 0; i < AMBIT_RES_TIN_CACHE_SLOTS; i++)
    {
        AmbitResTinCacheEntry *e = &g_res_tin_cache[i];
        if (e->valid && e->xid == cur_xid && e->cid == cur_cid &&
            strcmp(e->resource_id, res_id) == 0)
        {
            if (e->found)
            {
                *out_tin = e->tin;
                return true;
            }
            return false;
        }
    }

    {
        bool used_fast_path = false;
        Oid  ambit_nsp = get_namespace_oid("ambit", true);
        Oid  res_relid = OidIsValid(ambit_nsp) ? get_relname_relid("resources", ambit_nsp) : InvalidOid;

        if (OidIsValid(res_relid) && ActiveSnapshotSet())
        {
            Relation   res_rel = table_open(res_relid, AccessShareLock);
            Oid        pk_oid = RelationGetPrimaryKeyIndex(res_rel);
            AttrNumber id_att = get_attnum(res_relid, "id");
            AttrNumber tin_att = get_attnum(res_relid, "tin");

            if (OidIsValid(pk_oid) && id_att > 0 && tin_att > 0)
            {
                Snapshot    snap = GetActiveSnapshot();
                bool        pushed_snap = false;
                ScanKeyData skey;
                SysScanDesc sdesc;
                HeapTuple   tup;
                text       *id_txt = cstring_to_text(res_id);

                if (snap->curcid != cur_cid)
                {
                    PushCopiedSnapshot(snap);
                    UpdateActiveSnapshotCommandId();
                    pushed_snap = true;
                    snap = GetActiveSnapshot();
                }

                PG_TRY();
                {
                    ScanKeyInit(&skey, id_att, BTEqualStrategyNumber, F_TEXTEQ, PointerGetDatum(id_txt));
                    skey.sk_collation = TupleDescAttr(RelationGetDescr(res_rel), id_att - 1)->attcollation;
                    if (!OidIsValid(skey.sk_collation))
                        skey.sk_collation = DEFAULT_COLLATION_OID;
                    sdesc = systable_beginscan(res_rel, pk_oid, true, snap, 1, &skey);
                    tup = systable_getnext(sdesc);
                    if (HeapTupleIsValid(tup))
                    {
                        bool  isnull;
                        Datum d = heap_getattr(tup, tin_att, RelationGetDescr(res_rel), &isnull);
                        if (!isnull)
                        {
                            res_tin = (uint64) DatumGetInt64(d);
                            found = true;
                        }
                    }
                    systable_endscan(sdesc);
                }
                PG_FINALLY();
                {
                    if (pushed_snap)
                        PopActiveSnapshot();
                }
                PG_END_TRY();

                pfree(id_txt);
                used_fast_path = true;
            }
            table_close(res_rel, AccessShareLock);
        }

        if (!used_fast_path)
        {
            ambit_sys_enter(&sys_ctx);
            PG_TRY();
            {
                Oid   argtypes[1] = {TEXTOID};
                Datum argvals[1] = {CStringGetTextDatum(res_id)};
                char  argnulls[1] = {' '};
                int   ret;

                if (SPI_connect() != SPI_OK_CONNECT)
                    elog(ERROR, "ambit: SPI_connect failed in ambit_lookup_resource_tin");

                ret = SPI_execute_with_args(
                    "SELECT tin FROM ambit.resources WHERE id = $1",
                    1, argtypes, argvals, argnulls, false, 1);

                if (ret == SPI_OK_SELECT && SPI_processed == 1)
                {
                    bool  isnull;
                    Datum d = SPI_getbinval(SPI_tuptable->vals[0], SPI_tuptable->tupdesc, 1, &isnull);
                    if (!isnull)
                    {
                        res_tin = (uint64) DatumGetInt64(d);
                        found = true;
                    }
                }
                SPI_finish();
            }
            PG_FINALLY();
            {
                ambit_sys_exit(&sys_ctx);
            }
            PG_END_TRY();
        }
    }

    {
        AmbitResTinCacheEntry *slot = &g_res_tin_cache[g_res_tin_next];
        g_res_tin_next = (g_res_tin_next + 1) % AMBIT_RES_TIN_CACHE_SLOTS;
        slot->valid = true;
        slot->xid = cur_xid;
        slot->cid = cur_cid;
        strlcpy(slot->resource_id, res_id, sizeof(slot->resource_id));
        slot->found = found;
        slot->tin = res_tin;
    }

    if (found)
        *out_tin = res_tin;
    return found;
}

/* ============================================================================
 * Point Permission Check: ambit_can_c / ambit.can / ambit.accessible
 * ============================================================================ */
bool
ambit_can_c(const char *principal_id, bool is_admin,
            const char *allowed_scope,
            const char *permission_id, const char *resource_id)
{
    AmbitAuthSet auth;
    uint64       res_tin = 0;

    if (is_admin)
        return true;

    if (principal_id == NULL || principal_id[0] == '\0' ||
        permission_id == NULL || permission_id[0] == '\0' ||
        resource_id == NULL || resource_id[0] == '\0')
        return false;

    ambit_compute_auth_set(principal_id, false, allowed_scope, permission_id, &auth);
    if (auth.n_intervals == 0)
        return false;

    if (!ambit_lookup_resource_tin(resource_id, &res_tin))
        return false;

    return ambit_tin_in_intervals(res_tin, auth.intervals, auth.n_intervals);
}

Datum
ambit_can(PG_FUNCTION_ARGS)
{
    AmbitRoleInfo role;
    char         *principal_id;
    char         *permission_id;
    char         *resource_id;
    bool          res;

    ambit_lookup_current_role(&role);

    if (role.mode == AMBIT_ROLE_UNREGISTERED)
    {
        ereport(ERROR,
                (errcode(ERRCODE_INSUFFICIENT_PRIVILEGE),
                 errmsg("ambit.can(): role \"%s\" is not registered in ambit.db_roles",
                        GetUserNameFromId(GetOuterUserId(), false))));
    }

    if (role.mode == AMBIT_ROLE_ADMIN)
    {
        if (PG_ARGISNULL(0) || PG_ARGISNULL(1) || PG_ARGISNULL(2))
            PG_RETURN_BOOL(false);

        principal_id = text_to_cstring(PG_GETARG_TEXT_PP(0));
        permission_id = text_to_cstring(PG_GETARG_TEXT_PP(1));
        resource_id = text_to_cstring(PG_GETARG_TEXT_PP(2));

        res = ambit_can_c(principal_id, false, NULL, permission_id, resource_id);

        pfree(principal_id);
        pfree(permission_id);
        pfree(resource_id);
        PG_RETURN_BOOL(res);
    }
    else
    {
        char caller_principal[AMBIT_MAX_PRINCIPAL_LEN];
        char caller_scope[AMBIT_MAX_PRINCIPAL_LEN];
        bool caller_is_admin = false;
        bool has_scope = false;

        ambit_resolve_principal(caller_principal, sizeof(caller_principal),
                                &caller_is_admin,
                                caller_scope, sizeof(caller_scope),
                                &has_scope, true);

        if (PG_ARGISNULL(0))
            ereport(ERROR,
                    (errcode(ERRCODE_INSUFFICIENT_PRIVILEGE),
                     errmsg("ambit.can(): non-admin roles may only check their own principal")));

        principal_id = text_to_cstring(PG_GETARG_TEXT_PP(0));
        if (strcmp(principal_id, caller_principal) != 0)
        {
            pfree(principal_id);
            ereport(ERROR,
                    (errcode(ERRCODE_INSUFFICIENT_PRIVILEGE),
                     errmsg("ambit.can(): non-admin roles may only check their own principal")));
        }
        pfree(principal_id);

        if (PG_ARGISNULL(1) || PG_ARGISNULL(2))
            PG_RETURN_BOOL(false);

        permission_id = text_to_cstring(PG_GETARG_TEXT_PP(1));
        resource_id = text_to_cstring(PG_GETARG_TEXT_PP(2));

        res = ambit_can_c(caller_principal, false,
                          has_scope ? caller_scope : NULL,
                          permission_id, resource_id);

        pfree(permission_id);
        pfree(resource_id);
        PG_RETURN_BOOL(res);
    }
}

Datum
ambit_can_self(PG_FUNCTION_ARGS)
{
    char  principal[AMBIT_MAX_PRINCIPAL_LEN];
    char  scope[AMBIT_MAX_PRINCIPAL_LEN];
    bool  is_admin = false;
    bool  has_scope = false;
    char *permission_id;
    char *resource_id;
    bool  res;

    ambit_resolve_principal(principal, sizeof(principal), &is_admin,
                            scope, sizeof(scope), &has_scope, true);

    if (PG_ARGISNULL(0) || PG_ARGISNULL(1))
        PG_RETURN_BOOL(false);

    if (is_admin)
        PG_RETURN_BOOL(true);

    permission_id = text_to_cstring(PG_GETARG_TEXT_PP(0));
    resource_id = text_to_cstring(PG_GETARG_TEXT_PP(1));

    res = ambit_can_c(principal, false, has_scope ? scope : NULL,
                      permission_id, resource_id);

    pfree(permission_id);
    pfree(resource_id);
    PG_RETURN_BOOL(res);
}

Datum
ambit_accessible(PG_FUNCTION_ARGS)
{
    char  principal[AMBIT_MAX_PRINCIPAL_LEN];
    char  scope[AMBIT_MAX_PRINCIPAL_LEN];
    bool  is_admin = false;
    bool  has_scope = false;
    char *resource_id;
    char *permission_id;
    bool  res;

    /* Always validate caller role/principal even if args are NULL */
    ambit_resolve_principal(principal, sizeof(principal), &is_admin,
                            scope, sizeof(scope), &has_scope, true);

    if (is_admin)
        PG_RETURN_BOOL(true);

    if (PG_ARGISNULL(0) || PG_ARGISNULL(1))
        PG_RETURN_BOOL(false);

    resource_id = text_to_cstring(PG_GETARG_TEXT_PP(0));
    permission_id = text_to_cstring(PG_GETARG_TEXT_PP(1));

    res = ambit_can_c(principal, false, has_scope ? scope : NULL,
                      permission_id, resource_id);

    pfree(resource_id);
    pfree(permission_id);
    PG_RETURN_BOOL(res);
}

/*
 * Track 1 Stateless Visibility Predicate (LEAKPROOF — never leaks p_resource_id in errors):
 *   ambit.visible(p_resource_id text, p_principal_id text, p_permission text) RETURNS boolean
 */
Datum
ambit_visible(PG_FUNCTION_ARGS)
{
    AmbitRoleInfo role;
    char         *resource_id;
    char         *principal_id;
    char         *permission_id;
    bool          res;

    ambit_lookup_current_role(&role);

    if (role.mode == AMBIT_ROLE_UNREGISTERED)
    {
        ereport(ERROR,
                (errcode(ERRCODE_INSUFFICIENT_PRIVILEGE),
                 errmsg("ambit.visible(): role \"%s\" is not registered in ambit.db_roles",
                        GetUserNameFromId(GetOuterUserId(), false))));
    }

    if (role.mode == AMBIT_ROLE_ADMIN)
    {
        if (PG_ARGISNULL(0) || PG_ARGISNULL(1) || PG_ARGISNULL(2))
            PG_RETURN_BOOL(false);

        resource_id = text_to_cstring(PG_GETARG_TEXT_PP(0));
        principal_id = text_to_cstring(PG_GETARG_TEXT_PP(1));
        permission_id = text_to_cstring(PG_GETARG_TEXT_PP(2));

        res = ambit_can_c(principal_id, false, NULL, permission_id, resource_id);

        pfree(resource_id);
        pfree(principal_id);
        pfree(permission_id);
        PG_RETURN_BOOL(res);
    }
    else
    {
        char caller_principal[AMBIT_MAX_PRINCIPAL_LEN];
        char caller_scope[AMBIT_MAX_PRINCIPAL_LEN];
        bool caller_is_admin = false;
        bool has_scope = false;

        ambit_resolve_principal(caller_principal, sizeof(caller_principal),
                                &caller_is_admin,
                                caller_scope, sizeof(caller_scope),
                                &has_scope, true);

        if (PG_ARGISNULL(1))
            ereport(ERROR,
                    (errcode(ERRCODE_INSUFFICIENT_PRIVILEGE),
                     errmsg("ambit.visible(): non-admin roles may only check their own principal")));

        principal_id = text_to_cstring(PG_GETARG_TEXT_PP(1));
        if (strcmp(principal_id, caller_principal) != 0)
        {
            pfree(principal_id);
            ereport(ERROR,
                    (errcode(ERRCODE_INSUFFICIENT_PRIVILEGE),
                     errmsg("ambit.visible(): non-admin roles may only check their own principal")));
        }
        pfree(principal_id);

        if (PG_ARGISNULL(0) || PG_ARGISNULL(2))
            PG_RETURN_BOOL(false);

        resource_id = text_to_cstring(PG_GETARG_TEXT_PP(0));
        permission_id = text_to_cstring(PG_GETARG_TEXT_PP(2));

        res = ambit_can_c(caller_principal, false,
                          has_scope ? caller_scope : NULL,
                          permission_id, resource_id);

        pfree(resource_id);
        pfree(permission_id);
        PG_RETURN_BOOL(res);
    }
}

/*
 * Array overload:
 *   ambit.visible(p_resource_id text, p_principal_ids text[], p_permission text) RETURNS boolean
 */
Datum
ambit_visible_any(PG_FUNCTION_ARGS)
{
    AmbitRoleInfo role;
    ArrayType    *arr;
    Datum        *elems = NULL;
    bool         *nulls = NULL;
    int           nelems = 0;
    int           i;
    char         *resource_id;
    char         *permission_id;
    uint64        res_tin = 0;
    bool          have_tin = false;
    bool          res = false;

    ambit_lookup_current_role(&role);

    if (role.mode == AMBIT_ROLE_UNREGISTERED)
    {
        ereport(ERROR,
                (errcode(ERRCODE_INSUFFICIENT_PRIVILEGE),
                 errmsg("ambit.visible(): role \"%s\" is not registered in ambit.db_roles",
                        GetUserNameFromId(GetOuterUserId(), false))));
    }

    if (role.mode == AMBIT_ROLE_ADMIN)
    {
        if (PG_ARGISNULL(0) || PG_ARGISNULL(1) || PG_ARGISNULL(2))
            PG_RETURN_BOOL(false);

        arr = PG_GETARG_ARRAYTYPE_P(1);
        deconstruct_array(arr, TEXTOID, -1, false, TYPALIGN_INT,
                          &elems, &nulls, &nelems);
        if (nelems <= 0)
        {
            if (elems) pfree(elems);
            if (nulls) pfree(nulls);
            PG_RETURN_BOOL(false);
        }

        resource_id = text_to_cstring(PG_GETARG_TEXT_PP(0));
        permission_id = text_to_cstring(PG_GETARG_TEXT_PP(2));

        if (resource_id[0] != '\0' && permission_id[0] != '\0')
        {
            for (i = 0; i < nelems; i++)
            {
                char        *pid;
                AmbitAuthSet auth;

                if (nulls[i])
                    continue;
                pid = TextDatumGetCString(elems[i]);
                if (pid[0] == '\0')
                {
                    pfree(pid);
                    continue;
                }

                ambit_compute_auth_set(pid, false, NULL, permission_id, &auth);
                pfree(pid);

                if (auth.n_intervals == 0)
                    continue;

                if (!have_tin)
                {
                    if (!ambit_lookup_resource_tin(resource_id, &res_tin))
                        break;
                    have_tin = true;
                }

                if (ambit_tin_in_intervals(res_tin, auth.intervals, auth.n_intervals))
                {
                    res = true;
                    break;
                }
            }
        }

        pfree(resource_id);
        pfree(permission_id);
        if (elems) pfree(elems);
        if (nulls) pfree(nulls);
        PG_RETURN_BOOL(res);
    }
    else
    {
        char caller_principal[AMBIT_MAX_PRINCIPAL_LEN];
        char caller_scope[AMBIT_MAX_PRINCIPAL_LEN];
        bool caller_is_admin = false;
        bool has_scope = false;
        bool any_self = false;

        ambit_resolve_principal(caller_principal, sizeof(caller_principal),
                                &caller_is_admin,
                                caller_scope, sizeof(caller_scope),
                                &has_scope, true);

        if (PG_ARGISNULL(1))
            ereport(ERROR,
                    (errcode(ERRCODE_INSUFFICIENT_PRIVILEGE),
                     errmsg("ambit.visible(): non-admin roles may only check their own principal")));

        arr = PG_GETARG_ARRAYTYPE_P(1);
        deconstruct_array(arr, TEXTOID, -1, false, TYPALIGN_INT,
                          &elems, &nulls, &nelems);

        for (i = 0; i < nelems; i++)
        {
            char *pid;
            if (nulls[i])
                continue;
            pid = TextDatumGetCString(elems[i]);
            if (strcmp(pid, caller_principal) != 0)
            {
                pfree(pid);
                if (elems) pfree(elems);
                if (nulls) pfree(nulls);
                ereport(ERROR,
                        (errcode(ERRCODE_INSUFFICIENT_PRIVILEGE),
                         errmsg("ambit.visible(): non-admin roles may only check their own principal")));
            }
            any_self = true;
            pfree(pid);
        }

        if (elems) pfree(elems);
        if (nulls) pfree(nulls);

        if (!any_self || PG_ARGISNULL(0) || PG_ARGISNULL(2))
            PG_RETURN_BOOL(false);

        resource_id = text_to_cstring(PG_GETARG_TEXT_PP(0));
        permission_id = text_to_cstring(PG_GETARG_TEXT_PP(2));

        res = ambit_can_c(caller_principal, false,
                          has_scope ? caller_scope : NULL,
                          permission_id, resource_id);

        pfree(resource_id);
        pfree(permission_id);
        PG_RETURN_BOOL(res);
    }
}

/*
 * Track 1 Stateless Point Permission Check:
 *   ambit.allows(p_principal_id text, p_permission text, p_resource_id text) RETURNS boolean
 */
Datum
ambit_allows(PG_FUNCTION_ARGS)
{
    return ambit_can(fcinfo);
}

/* ============================================================================
 * Ancestor tin lookup for GiST leaf construction (with per-tx C cache)
 * ============================================================================ */
static int
ambit_fetch_ancestors_uncached(const char *resource_id,
                               uint64 *out_tin,
                               uint64 *out_anc_tins,
                               int max_anc,
                               bool *out_truncated)
{
    AmbitSysCtx sys_ctx;
    int         count = 0;

    *out_tin = 0;
    *out_truncated = false;

    ambit_sys_enter(&sys_ctx);
    PG_TRY();
    {
        Oid    argtypes[1] = {TEXTOID};
        Datum  argvals[1] = {CStringGetTextDatum(resource_id)};
        char   argnulls[1] = {' '};
        int    ret;
        uint64 row;

        if (SPI_connect() != SPI_OK_CONNECT)
            elog(ERROR, "ambit: SPI_connect failed in get_resource_ancestors");

        ret = SPI_execute_with_args(
            "WITH RECURSIVE anc(id, parent_id, tin, depth) AS ("
            "  SELECT id, parent_id, tin, 0 FROM ambit.resources WHERE id = $1 "
            "  UNION ALL "
            "  SELECT r.id, r.parent_id, r.tin, a.depth + 1 "
            "  FROM ambit.resources r "
            "  JOIN anc a ON r.id = a.parent_id "
            "  WHERE a.depth < 64"
            ") "
            "SELECT tin FROM anc ORDER BY depth ASC",
            1, argtypes, argvals, argnulls, false, 0);

        if (ret != SPI_OK_SELECT || SPI_processed == 0)
            ereport(ERROR,
                    (errcode(ERRCODE_FOREIGN_KEY_VIOLATION),
                     errmsg("ambit: resource \"%s\" does not exist", resource_id)));

        for (row = 0; row < SPI_processed; row++)
        {
            bool   isnull;
            uint64 t = (uint64) DatumGetInt64(
                SPI_getbinval(SPI_tuptable->vals[row], SPI_tuptable->tupdesc, 1, &isnull));
            if (row == 0)
                *out_tin = t;
            if (count < max_anc)
                out_anc_tins[count++] = t;
            else
                *out_truncated = true;
        }

        SPI_finish();
    }
    PG_FINALLY();
    {
        ambit_sys_exit(&sys_ctx);
    }
    PG_END_TRY();

    return count;
}

static const AmbitAncCacheEntry *
ambit_get_or_load_anc_cache(TransactionId cur_xid, const char *resource_id)
{
    int                i;
    uint64             tin = 0;
    uint64             anc[AMBIT_MAX_ANCESTORS];
    bool               trunc = false;
    int                n_anc;
    AmbitAncCacheEntry *slot;

    if (cur_xid != InvalidTransactionId)
    {
        for (i = 0; i < AMBIT_ANC_CACHE_SLOTS; i++)
        {
            if (g_anc_cache[i].valid &&
                g_anc_cache[i].xid == cur_xid &&
                strcmp(g_anc_cache[i].resource_id, resource_id) == 0)
            {
                return &g_anc_cache[i];
            }
        }
    }

    n_anc = ambit_fetch_ancestors_uncached(resource_id, &tin, anc, AMBIT_MAX_ANCESTORS, &trunc);

    slot = &g_anc_cache[g_anc_cache_next];
    g_anc_cache_next = (g_anc_cache_next + 1) % AMBIT_ANC_CACHE_SLOTS;
    slot->valid = (cur_xid != InvalidTransactionId);
    slot->xid = cur_xid;
    strlcpy(slot->resource_id, resource_id, sizeof(slot->resource_id));
    slot->tin = tin;
    slot->n_anc = n_anc;
    slot->truncated = trunc;
    memcpy(slot->anc_tins, anc, (size_t) n_anc * sizeof(uint64));
    return slot;
}

int
ambit_get_resource_ancestors(const char *resource_id,
                             uint64 *out_tin,
                             uint64 *out_anc_tins,
                             int max_anc,
                             bool *out_truncated)
{
    TransactionId cur_xid = GetTopTransactionIdIfAny();
    int           i;

    *out_tin = 0;
    *out_truncated = false;

    /* Fast zero-SPI path for a resource just inserted by ambit_create_resource_c() */
    if (cur_xid != InvalidTransactionId &&
        g_last_created.valid &&
        g_last_created.xid == cur_xid &&
        strcmp(g_last_created.res_id, resource_id) == 0)
    {
        *out_tin = g_last_created.tin;
        if (!g_last_created.has_parent)
        {
            if (max_anc >= 1)
            {
                out_anc_tins[0] = g_last_created.tin;
                return 1;
            }
            *out_truncated = true;
            return 0;
        }
        else
        {
            const AmbitAncCacheEntry *parent_ent =
                ambit_get_or_load_anc_cache(cur_xid, g_last_created.parent_id);
            int count = 0;
            int k;

            if (count < max_anc)
                out_anc_tins[count++] = g_last_created.tin;
            else
                *out_truncated = true;

            for (k = 0; k < parent_ent->n_anc; k++)
            {
                if (count < max_anc)
                    out_anc_tins[count++] = parent_ent->anc_tins[k];
                else
                    *out_truncated = true;
            }
            if (parent_ent->truncated)
                *out_truncated = true;
            return count;
        }
    }

    /* Check per-tx direct cache */
    if (cur_xid != InvalidTransactionId)
    {
        for (i = 0; i < AMBIT_ANC_CACHE_SLOTS; i++)
        {
            const AmbitAncCacheEntry *e = &g_anc_cache[i];
            if (e->valid && e->xid == cur_xid &&
                strcmp(e->resource_id, resource_id) == 0)
            {
                int count = (e->n_anc < max_anc) ? e->n_anc : max_anc;
                *out_tin = e->tin;
                memcpy(out_anc_tins, e->anc_tins, (size_t) count * sizeof(uint64));
                *out_truncated = e->truncated || (e->n_anc > max_anc);
                return count;
            }
        }
    }

    return ambit_fetch_ancestors_uncached(resource_id, out_tin, out_anc_tins,
                                          max_anc, out_truncated);
}

/* ============================================================================
 * Euler Tree Maintenance: Fast Iterative C DFS Rebuild & Subtree Re-spacing
 * ============================================================================ */
typedef struct NodeHashEntry
{
    char  id[256];
    int32 idx;
} NodeHashEntry;

static void
ambit_bump_tree_version(void)
{
    SPI_execute("UPDATE ambit_sys.state SET tree_version = tree_version + 1", false, 0);
}

/*
 * Rebuilds (tin, tout) for either the entire tree (root_id == NULL)
 * or a specific subtree rooted at root_id inside [range_lo, range_hi].
 * Caller must already be inside SPI_connect() with ambit_sys_enter().
 */
static void
ambit_assign_euler_dfs(const char *root_id, int64 range_lo, int64 range_hi)
{
    int            ret;
    int64          n;
    char         **ids;
    char         **parent_ids;
    int32         *first_child;
    int32         *next_sibling;
    bool          *is_root;
    int64         *tins;
    int64         *touts;
    HASHCTL        hctl;
    HTAB          *id_map;
    int64          i;
    int64          step;
    int64          timer = 0;
    int32         *stack_node;
    int8          *stack_state; /* 0 = enter, 1 = exit */
    int64          sp = 0;
    Datum         *d_ids;
    Datum         *d_tins;
    Datum         *d_touts;
    ArrayType     *arr_ids;
    ArrayType     *arr_tins;
    ArrayType     *arr_touts;
    Oid            utypes[3] = {TEXTARRAYOID, INT8ARRAYOID, INT8ARRAYOID};
    Datum          uvals[3];
    char           unulls[3] = {' ', ' ', ' '};

    if (root_id == NULL)
    {
        ret = SPI_execute(
            "SELECT id, parent_id FROM ambit.resources ORDER BY id",
            false, 0);
    }
    else
    {
        Oid   atypes[1] = {TEXTOID};
        Datum avals[1] = {CStringGetTextDatum(root_id)};
        char  anulls[1] = {' '};

        ret = SPI_execute_with_args(
            "WITH RECURSIVE sub(id, parent_id) AS ("
            "  SELECT id, parent_id FROM ambit.resources WHERE id = $1 "
            "  UNION ALL "
            "  SELECT r.id, r.parent_id FROM ambit.resources r "
            "  JOIN sub s ON r.parent_id = s.id"
            ") "
            "SELECT id, parent_id FROM sub ORDER BY id",
            1, atypes, avals, anulls, false, 0);
    }

    if (ret != SPI_OK_SELECT)
        elog(ERROR, "ambit: failed to load resources for Euler DFS");

    n = (int64) SPI_processed;
    if (n == 0)
        return;

    if ((range_hi - range_lo) < (2 * n + 2))
        ereport(ERROR,
                (errcode(ERRCODE_PROGRAM_LIMIT_EXCEEDED),
                 errmsg("ambit: insufficient interval span [%lld, %lld] for %lld nodes",
                        (long long) range_lo, (long long) range_hi, (long long) n)));

    ids = (char **) palloc(sizeof(char *) * n);
    parent_ids = (char **) palloc(sizeof(char *) * n);
    first_child = (int32 *) palloc(sizeof(int32) * n);
    next_sibling = (int32 *) palloc(sizeof(int32) * n);
    is_root = (bool *) palloc0(sizeof(bool) * n);
    tins = (int64 *) palloc0(sizeof(int64) * n);
    touts = (int64 *) palloc0(sizeof(int64) * n);

    memset(&hctl, 0, sizeof(hctl));
    hctl.keysize = 256;
    hctl.entrysize = sizeof(NodeHashEntry);
    hctl.hcxt = CurrentMemoryContext;
    id_map = hash_create("ambit_euler_map", (long) Max(n, 64), &hctl,
                         HASH_ELEM | HASH_STRINGS | HASH_CONTEXT);

    for (i = 0; i < n; i++)
    {
        bool           isnull;
        Datum          d;
        NodeHashEntry *ent;
        bool           found;
        char           keybuf[256];

        d = SPI_getbinval(SPI_tuptable->vals[i], SPI_tuptable->tupdesc, 1, &isnull);
        ids[i] = TextDatumGetCString(d);

        d = SPI_getbinval(SPI_tuptable->vals[i], SPI_tuptable->tupdesc, 2, &isnull);
        parent_ids[i] = isnull ? NULL : TextDatumGetCString(d);

        first_child[i] = -1;
        next_sibling[i] = -1;

        memset(keybuf, 0, sizeof(keybuf));
        strlcpy(keybuf, ids[i], sizeof(keybuf));
        ent = (NodeHashEntry *) hash_search(id_map, keybuf, HASH_ENTER, &found);
        ent->idx = (int32) i;
    }

    /* Build adjacency lists in reverse so children visit in ascending id order */
    for (i = n - 1; i >= 0; i--)
    {
        if (parent_ids[i] == NULL || (root_id != NULL && strcmp(ids[i], root_id) == 0))
        {
            is_root[i] = true;
        }
        else
        {
            char           keybuf[256];
            NodeHashEntry *pent;

            memset(keybuf, 0, sizeof(keybuf));
            strlcpy(keybuf, parent_ids[i], sizeof(keybuf));
            pent = (NodeHashEntry *) hash_search(id_map, keybuf, HASH_FIND, NULL);
            if (pent == NULL)
            {
                is_root[i] = true;
            }
            else
            {
                int32 p = pent->idx;
                next_sibling[i] = first_child[p];
                first_child[p] = (int32) i;
            }
        }
    }

    /* Iterative DFS */
    stack_node = (int32 *) palloc(sizeof(int32) * (2 * n + 4));
    stack_state = (int8 *) palloc(sizeof(int8) * (2 * n + 4));

    step = (range_hi - range_lo) / (2 * n + 2);
    if (step < 1)
        step = 1;

    for (i = n - 1; i >= 0; i--)
    {
        if (is_root[i])
        {
            stack_node[sp] = (int32) i;
            stack_state[sp] = 0;
            sp++;
        }
    }

    while (sp > 0)
    {
        int32 u = stack_node[--sp];
        int8  st = stack_state[sp];

        if (st == 0)
        {
            int32 c;
            int32 child_count = 0;

            timer++;
            tins[u] = range_lo + timer * step;

            /* Push exit marker */
            stack_node[sp] = u;
            stack_state[sp] = 1;
            sp++;

            /* Count & push children in reverse so first child pops first */
            for (c = first_child[u]; c != -1; c = next_sibling[c])
                child_count++;

            if (child_count > 0)
            {
                int32 pos = (int32) sp + child_count - 1;
                for (c = first_child[u]; c != -1; c = next_sibling[c])
                {
                    stack_node[pos] = c;
                    stack_state[pos] = 0;
                    pos--;
                }
                sp += child_count;
            }
        }
        else
        {
            timer++;
            touts[u] = range_lo + timer * step;
        }
    }

    /* Bulk update ambit.resources via unnest() */
    d_ids = (Datum *) palloc(sizeof(Datum) * n);
    d_tins = (Datum *) palloc(sizeof(Datum) * n);
    d_touts = (Datum *) palloc(sizeof(Datum) * n);

    for (i = 0; i < n; i++)
    {
        d_ids[i] = CStringGetTextDatum(ids[i]);
        d_tins[i] = Int64GetDatum(tins[i]);
        d_touts[i] = Int64GetDatum(touts[i]);
    }

    arr_ids = construct_array(d_ids, (int) n, TEXTOID, -1, false, TYPALIGN_INT);
    arr_tins = construct_array(d_tins, (int) n, INT8OID, 8, true, TYPALIGN_DOUBLE);
    arr_touts = construct_array(d_touts, (int) n, INT8OID, 8, true, TYPALIGN_DOUBLE);

    uvals[0] = PointerGetDatum(arr_ids);
    uvals[1] = PointerGetDatum(arr_tins);
    uvals[2] = PointerGetDatum(arr_touts);

    ambit_set_in_tree_maintenance(true);
    PG_TRY();
    {
        ret = SPI_execute_with_args(
            "UPDATE ambit.resources r "
            "SET tin = v.tin, tout = v.tout "
            "FROM UNNEST($1::text[], $2::bigint[], $3::bigint[]) AS v(id, tin, tout) "
            "WHERE r.id = v.id",
            3, utypes, uvals, unulls, false, 0);
        if (ret != SPI_OK_UPDATE)
            elog(ERROR, "ambit: bulk Euler UPDATE failed");

        ambit_bump_tree_version();
        ambit_invalidate_tree_caches();
    }
    PG_FINALLY();
    {
        ambit_set_in_tree_maintenance(false);
    }
    PG_END_TRY();

    hash_destroy(id_map);
}

/* ============================================================================
 * Refresh registered GiST sort index columns when resources move or rebuild
 * ============================================================================ */
static bool
ambit_table_has_any_rows(const char *tbl_regclass_text)
{
    StringInfoData q;
    int            ret;
    bool           has_rows = true;

    initStringInfo(&q);
    appendStringInfo(&q, "SELECT EXISTS (SELECT 1 FROM %s LIMIT 1)", tbl_regclass_text);
    ret = SPI_execute(q.data, true, 1);
    if (ret == SPI_OK_SELECT && SPI_processed == 1)
    {
        bool  isnull = false;
        Datum d = SPI_getbinval(SPI_tuptable->vals[0], SPI_tuptable->tupdesc, 1, &isnull);
        if (!isnull)
            has_rows = DatumGetBool(d);
    }
    pfree(q.data);
    return has_rows;
}

void
ambit_refresh_sort_indexes_for_subtree(uint64 sub_tin, uint64 sub_tout)
{
    AmbitSysCtx sys_ctx;

    ambit_sys_enter(&sys_ctx);
    ambit_set_refreshing_keys(true);
    PG_TRY();
    {
        int    ret;
        uint64 i;
        uint64 n_idx;

        if (SPI_connect() != SPI_OK_CONNECT)
            elog(ERROR, "ambit: SPI_connect failed in refresh_sort_indexes");

        /*
         * Step A: Refresh automatic _ambit_tin columns on protected & indexed tables.
         */
        {
            bool is_subtree = (sub_tin > 0 || sub_tout < (uint64) AMBIT_MAX_TIN);
            Oid  sys_nsp = get_namespace_oid("ambit_sys", true);
            bool has_indexed_tbl = (OidIsValid(sys_nsp) &&
                                    OidIsValid(get_relname_relid("indexed_tables", sys_nsp)));

            if (is_subtree)
            {
                Oid   atypes[2] = {INT8OID, INT8OID};
                Datum avals[2] = {Int64GetDatum((int64) sub_tin), Int64GetDatum((int64) sub_tout)};
                char  anulls[2] = {' ', ' '};

                if (has_indexed_tbl)
                {
                    ret = SPI_execute_with_args(
                        "SELECT DISTINCT src.tbl, src.rcol "
                        "FROM ("
                        "  SELECT tp.table_regclass AS tbl_oid, tp.table_regclass::text AS tbl, "
                        "         tp.resource_column AS rcol, tp.resource_type AS rtype "
                        "  FROM ambit.table_policies tp WHERE tp.owner_column IS NULL "
                        "  UNION ALL "
                        "  SELECT it.table_regclass AS tbl_oid, it.table_regclass::text AS tbl, "
                        "         it.resource_column AS rcol, it.resource_type AS rtype "
                        "  FROM ambit_sys.indexed_tables it"
                        ") src "
                        "JOIN pg_catalog.pg_attribute a "
                        "  ON a.attrelid = src.tbl_oid "
                        " AND a.attname = '_ambit_tin' "
                        " AND NOT a.attisdropped "
                        "WHERE src.rtype IS NULL OR EXISTS ("
                        "  SELECT 1 FROM ambit.resources r "
                        "  WHERE r.tin >= $1 AND r.tin <= $2 "
                        "    AND r.resource_type = src.rtype"
                        ")",
                        2, atypes, avals, anulls, false, 0);
                }
                else
                {
                    ret = SPI_execute_with_args(
                        "SELECT tp.table_regclass::text, tp.resource_column "
                        "FROM ambit.table_policies tp "
                        "JOIN pg_catalog.pg_attribute a "
                        "  ON a.attrelid = tp.table_regclass "
                        " AND a.attname = '_ambit_tin' "
                        " AND NOT a.attisdropped "
                        "WHERE tp.owner_column IS NULL "
                        "  AND EXISTS ("
                        "    SELECT 1 FROM ambit.resources r "
                        "    WHERE r.tin >= $1 AND r.tin <= $2 "
                        "      AND r.resource_type = tp.resource_type"
                        "  )",
                        2, atypes, avals, anulls, false, 0);
                }
            }
            else
            {
                if (has_indexed_tbl)
                {
                    ret = SPI_execute(
                        "SELECT DISTINCT src.tbl, src.rcol "
                        "FROM ("
                        "  SELECT tp.table_regclass AS tbl_oid, tp.table_regclass::text AS tbl, "
                        "         tp.resource_column AS rcol "
                        "  FROM ambit.table_policies tp WHERE tp.owner_column IS NULL "
                        "  UNION ALL "
                        "  SELECT it.table_regclass AS tbl_oid, it.table_regclass::text AS tbl, "
                        "         it.resource_column AS rcol "
                        "  FROM ambit_sys.indexed_tables it"
                        ") src "
                        "JOIN pg_catalog.pg_attribute a "
                        "  ON a.attrelid = src.tbl_oid "
                        " AND a.attname = '_ambit_tin' "
                        " AND NOT a.attisdropped",
                        true, 0);
                }
                else
                {
                    ret = SPI_execute(
                        "SELECT tp.table_regclass::text, tp.resource_column "
                        "FROM ambit.table_policies tp "
                        "JOIN pg_catalog.pg_attribute a "
                        "  ON a.attrelid = tp.table_regclass "
                        " AND a.attname = '_ambit_tin' "
                        " AND NOT a.attisdropped "
                        "WHERE tp.owner_column IS NULL",
                        true, 0);
                }
            }

            if (ret == SPI_OK_SELECT && SPI_processed > 0)
            {
                uint64 n_tin = SPI_processed;
                char **t_tbls = (char **) palloc(sizeof(char *) * n_tin);
                char **t_rcols = (char **) palloc(sizeof(char *) * n_tin);

                for (i = 0; i < n_tin; i++)
                {
                    bool isnull;
                    t_tbls[i] = TextDatumGetCString(SPI_getbinval(SPI_tuptable->vals[i], SPI_tuptable->tupdesc, 1, &isnull));
                    t_rcols[i] = TextDatumGetCString(SPI_getbinval(SPI_tuptable->vals[i], SPI_tuptable->tupdesc, 2, &isnull));
                }

                if (is_subtree)
                    SPI_execute("SET LOCAL enable_seqscan = off", false, 0);

                for (i = 0; i < n_tin; i++)
                {
                    StringInfoData tsql;
                    const char    *skip_res;

                    if (!ambit_table_has_any_rows(t_tbls[i]))
                        continue;

                    skip_res = ambit_get_reparenting_res_id();
                    initStringInfo(&tsql);
                    if (is_subtree)
                    {
                        if (skip_res != NULL)
                        {
                            Oid   atypes[3] = {INT8OID, INT8OID, TEXTOID};
                            Datum avals[3] = {
                                Int64GetDatum((int64) sub_tin),
                                Int64GetDatum((int64) sub_tout),
                                CStringGetTextDatum(skip_res)
                            };
                            char  anulls[3] = {' ', ' ', ' '};

                            appendStringInfo(&tsql,
                                "UPDATE %s AS t "
                                "SET _ambit_tin = r.tin "
                                "FROM ambit.resources r "
                                "WHERE r.tin >= $1 AND r.tin <= $2 "
                                "  AND r.id <> $3 "
                                "  AND r.id = t.%s "
                                "  AND t._ambit_tin IS DISTINCT FROM r.tin",
                                t_tbls[i], quote_identifier(t_rcols[i]));
                            SPI_execute_with_args(tsql.data, 3, atypes, avals, anulls, false, 0);
                        }
                        else
                        {
                            Oid   atypes[2] = {INT8OID, INT8OID};
                            Datum avals[2] = {Int64GetDatum((int64) sub_tin), Int64GetDatum((int64) sub_tout)};
                            char  anulls[2] = {' ', ' '};

                            appendStringInfo(&tsql,
                                "UPDATE %s AS t "
                                "SET _ambit_tin = r.tin "
                                "FROM ambit.resources r "
                                "WHERE r.tin >= $1 AND r.tin <= $2 "
                                "  AND r.id = t.%s "
                                "  AND t._ambit_tin IS DISTINCT FROM r.tin",
                                t_tbls[i], quote_identifier(t_rcols[i]));
                            SPI_execute_with_args(tsql.data, 2, atypes, avals, anulls, false, 0);
                        }
                    }
                    else
                    {
                        if (skip_res != NULL)
                        {
                            Oid   atypes[1] = {TEXTOID};
                            Datum avals[1] = {CStringGetTextDatum(skip_res)};
                            char  anulls[1] = {' '};

                            appendStringInfo(&tsql,
                                "UPDATE %s AS t "
                                "SET _ambit_tin = r.tin "
                                "FROM ambit.resources r "
                                "WHERE r.id <> $1 "
                                "  AND r.id = t.%s "
                                "  AND t._ambit_tin IS DISTINCT FROM r.tin",
                                t_tbls[i], quote_identifier(t_rcols[i]));
                            SPI_execute_with_args(tsql.data, 1, atypes, avals, anulls, false, 0);
                        }
                        else
                        {
                            appendStringInfo(&tsql,
                                "UPDATE %s AS t "
                                "SET _ambit_tin = r.tin "
                                "FROM ambit.resources r "
                                "WHERE r.id = t.%s "
                                "  AND t._ambit_tin IS DISTINCT FROM r.tin",
                                t_tbls[i], quote_identifier(t_rcols[i]));
                            SPI_execute(tsql.data, false, 0);
                        }
                    }
                    pfree(tsql.data);
                }

                if (is_subtree)
                    SPI_execute("RESET enable_seqscan", false, 0);
            }
        }

        /* Step B: Refresh registered combined GiST sort index columns */
        ret = SPI_execute(
            "SELECT table_regclass::text, key_column, resource_column, sort_expr, tie_column "
            "FROM ambit_sys.sort_indexes",
            true, 0);

        if (ret == SPI_OK_SELECT && SPI_processed > 0)
        {
            char **tbls;
            char **kcols;
            char **rcols;
            char **sexprs;
            char **tcols;

            /* Copy index definitions before executing updates */
            n_idx = SPI_processed;
            tbls = (char **) palloc(sizeof(char *) * n_idx);
            kcols = (char **) palloc(sizeof(char *) * n_idx);
            rcols = (char **) palloc(sizeof(char *) * n_idx);
            sexprs = (char **) palloc(sizeof(char *) * n_idx);
            tcols = (char **) palloc(sizeof(char *) * n_idx);

            for (i = 0; i < n_idx; i++)
            {
                bool isnull;
                tbls[i] = TextDatumGetCString(SPI_getbinval(SPI_tuptable->vals[i], SPI_tuptable->tupdesc, 1, &isnull));
                kcols[i] = TextDatumGetCString(SPI_getbinval(SPI_tuptable->vals[i], SPI_tuptable->tupdesc, 2, &isnull));
                rcols[i] = TextDatumGetCString(SPI_getbinval(SPI_tuptable->vals[i], SPI_tuptable->tupdesc, 3, &isnull));
                sexprs[i] = TextDatumGetCString(SPI_getbinval(SPI_tuptable->vals[i], SPI_tuptable->tupdesc, 4, &isnull));
                tcols[i] = TextDatumGetCString(SPI_getbinval(SPI_tuptable->vals[i], SPI_tuptable->tupdesc, 5, &isnull));
            }

            for (i = 0; i < n_idx; i++)
            {
                StringInfoData sql;
                const char    *skip_res;
                bool           is_subtree;

                if (!ambit_table_has_any_rows(tbls[i]))
                    continue;

                skip_res = ambit_get_reparenting_res_id();
                is_subtree = (sub_tin > 0 || sub_tout < (uint64) AMBIT_MAX_TIN);

                /*
                 * For localized subtree moves/respaces, PostgreSQL cannot estimate
                 * the cardinality of recursive CTE _sub and may choose a full table
                 * sequential scan on the target table. Prefer the unique resource_id
                 * index (restored automatically by ambit_sys_exit's GUC nest level).
                 */
                if (is_subtree)
                    SPI_execute("SET LOCAL enable_seqscan = off", false, 0);

                initStringInfo(&sql);
                appendStringInfo(&sql,
                    "WITH RECURSIVE "
                    "_roots AS ("
                    "  SELECT r.id, r.parent_id, r.tin "
                    "  FROM ambit.resources r "
                    "  WHERE r.tin >= $1 AND r.tin <= $2 AND r.tout <= $2 "
                    "    AND (r.parent_id IS NULL OR NOT EXISTS ("
                    "      SELECT 1 FROM ambit.resources p "
                    "      WHERE p.id = r.parent_id AND p.tin >= $1 AND p.tin <= $2 AND p.tout <= $2"
                    "    ))"
                    "), "
                    "_up(_root_id, _cur_parent, _anc_tins, _depth) AS ("
                    "  SELECT r.id, r.parent_id, ARRAY[r.tin], 1 FROM _roots r "
                    "  UNION ALL "
                    "  SELECT u._root_id, p.parent_id, (u._anc_tins || p.tin)[1:16], u._depth + 1 "
                    "  FROM _up u JOIN ambit.resources p ON p.id = u._cur_parent "
                    "  WHERE u._depth < 16"
                    "), "
                    "_root_anc AS ("
                    "  SELECT DISTINCT ON (_root_id) _root_id, _anc_tins "
                    "  FROM _up ORDER BY _root_id, _depth DESC"
                    "), "
                    "_sub(_res_id, _tin, _anc_tins) AS ("
                    "  SELECT r.id, r.tin, ra._anc_tins "
                    "  FROM _roots r JOIN _root_anc ra ON ra._root_id = r.id "
                    "  UNION ALL "
                    "  SELECT c.id, c.tin, (ARRAY[c.tin] || s._anc_tins)[1:16] "
                    "  FROM ambit.resources c JOIN _sub s ON c.parent_id = s._res_id"
                    ") "
                    "UPDATE %s AS t "
                    "SET %s = ambit_sys.pack_key(COALESCE(ambit.to_sort_val(%s), 0.0::double precision), COALESCE(ambit.to_tie_val(t.%s), 0::bigint), _sub._tin, _sub._anc_tins) "
                    "FROM _sub "
                    "WHERE _sub._res_id = t.%s%s",
                    tbls[i],
                    quote_identifier(kcols[i]),
                    sexprs[i],
                    quote_identifier(tcols[i]),
                    quote_identifier(rcols[i]),
                    skip_res != NULL ? " AND _sub._res_id <> $3" : "");

                if (skip_res != NULL)
                {
                    Oid   atypes[3] = {INT8OID, INT8OID, TEXTOID};
                    Datum avals[3] = {
                        Int64GetDatum((int64) sub_tin),
                        Int64GetDatum((int64) sub_tout),
                        CStringGetTextDatum(skip_res)
                    };
                    char  anulls[3] = {' ', ' ', ' '};
                    SPI_execute_with_args(sql.data, 3, atypes, avals, anulls, false, 0);
                }
                else
                {
                    Oid   atypes[2] = {INT8OID, INT8OID};
                    Datum avals[2] = {Int64GetDatum((int64) sub_tin), Int64GetDatum((int64) sub_tout)};
                    char  anulls[2] = {' ', ' '};
                    SPI_execute_with_args(sql.data, 2, atypes, avals, anulls, false, 0);
                }
                pfree(sql.data);
            }
        }

        /* Step C: Refresh composite ambit_ckey columns (ambit_sys.ckey_indexes) */
        {
            Oid sys_nsp = get_namespace_oid("ambit_sys", true);
            if (OidIsValid(sys_nsp) && OidIsValid(get_relname_relid("ckey_indexes", sys_nsp)))
            {
                ret = SPI_execute(
                    "SELECT ck.table_regclass::text, ck.key_column, ck.resource_column, "
                    "       ck.col_attnums, ck.col_collations, ck.col_descs, ck.col_nulls_first "
                    "FROM ambit_sys.ckey_indexes ck "
                    "JOIN pg_catalog.pg_class c ON c.oid = ck.table_regclass "
                    "ORDER BY ck.table_regclass, ck.index_name",
                    true, 0);

                if (ret == SPI_OK_SELECT && SPI_processed > 0)
                {
                    uint64      n_ck = SPI_processed;
                    char      **ck_tbls = (char **) palloc(sizeof(char *) * n_ck);
                    char      **ck_kcols = (char **) palloc(sizeof(char *) * n_ck);
                    char      **ck_rcols = (char **) palloc(sizeof(char *) * n_ck);
                    Datum      *ck_atts = (Datum *) palloc(sizeof(Datum) * n_ck);
                    Datum      *ck_colls = (Datum *) palloc(sizeof(Datum) * n_ck);
                    Datum      *ck_descs = (Datum *) palloc(sizeof(Datum) * n_ck);
                    Datum      *ck_nfirst = (Datum *) palloc(sizeof(Datum) * n_ck);
                    const char *prev_ck_tbl = NULL;
                    bool        prev_ck_has_rows = true;

                    for (i = 0; i < n_ck; i++)
                    {
                        HeapTuple tup = SPI_tuptable->vals[i];
                        TupleDesc td = SPI_tuptable->tupdesc;
                        bool      isnull;

                        ck_tbls[i] = TextDatumGetCString(SPI_getbinval(tup, td, 1, &isnull));
                        ck_kcols[i] = TextDatumGetCString(SPI_getbinval(tup, td, 2, &isnull));
                        ck_rcols[i] = TextDatumGetCString(SPI_getbinval(tup, td, 3, &isnull));
                        ck_atts[i] = datumCopy(SPI_getbinval(tup, td, 4, &isnull), false, -1);
                        ck_colls[i] = datumCopy(SPI_getbinval(tup, td, 5, &isnull), false, -1);
                        ck_descs[i] = datumCopy(SPI_getbinval(tup, td, 6, &isnull), false, -1);
                        ck_nfirst[i] = datumCopy(SPI_getbinval(tup, td, 7, &isnull), false, -1);
                    }

                    for (i = 0; i < n_ck; i++)
                    {
                        StringInfoData sql;
                        const char    *skip_res;
                        bool           is_subtree;
                        bool           has_rows;

                        if (prev_ck_tbl != NULL && strcmp(prev_ck_tbl, ck_tbls[i]) == 0)
                        {
                            has_rows = prev_ck_has_rows;
                        }
                        else
                        {
                            has_rows = ambit_table_has_any_rows(ck_tbls[i]);
                            prev_ck_tbl = ck_tbls[i];
                            prev_ck_has_rows = has_rows;
                        }

                        if (!has_rows)
                            continue;

                        skip_res = ambit_get_reparenting_res_id();
                        is_subtree = (sub_tin > 0 || sub_tout < (uint64) AMBIT_MAX_TIN);

                        if (is_subtree)
                            SPI_execute("SET LOCAL enable_seqscan = off", false, 0);

                        initStringInfo(&sql);
                        appendStringInfo(&sql,
                            "WITH RECURSIVE "
                            "_roots AS ("
                            "  SELECT r.id, r.parent_id, r.tin "
                            "  FROM ambit.resources r "
                            "  WHERE r.tin >= $1 AND r.tin <= $2 AND r.tout <= $2 "
                            "    AND (r.parent_id IS NULL OR NOT EXISTS ("
                            "      SELECT 1 FROM ambit.resources p "
                            "      WHERE p.id = r.parent_id AND p.tin >= $1 AND p.tin <= $2 AND p.tout <= $2"
                            "    ))"
                            "), "
                            "_up(_root_id, _cur_parent, _anc_tins, _depth) AS ("
                            "  SELECT r.id, r.parent_id, ARRAY[r.tin], 1 FROM _roots r "
                            "  UNION ALL "
                            "  SELECT u._root_id, p.parent_id, (u._anc_tins || p.tin)[1:16], u._depth + 1 "
                            "  FROM _up u JOIN ambit.resources p ON p.id = u._cur_parent "
                            "  WHERE u._depth < 16"
                            "), "
                            "_root_anc AS ("
                            "  SELECT DISTINCT ON (_root_id) _root_id, _anc_tins "
                            "  FROM _up ORDER BY _root_id, _depth DESC"
                            "), "
                            "_sub(_res_id, _tin, _anc_tins) AS ("
                            "  SELECT r.id, r.tin, ra._anc_tins "
                            "  FROM _roots r JOIN _root_anc ra ON ra._root_id = r.id "
                            "  UNION ALL "
                            "  SELECT c.id, c.tin, (ARRAY[c.tin] || s._anc_tins)[1:16] "
                            "  FROM ambit.resources c JOIN _sub s ON c.parent_id = s._res_id"
                            ") "
                            "UPDATE %s AS t "
                            "SET %s = ambit_sys.build_row_ckey(t, $3::smallint[], $4::oid[], $5::boolean[], $6::boolean[], _sub._tin, _sub._anc_tins) "
                            "FROM _sub "
                            "WHERE _sub._res_id = t.%s%s",
                            ck_tbls[i],
                            quote_identifier(ck_kcols[i]),
                            quote_identifier(ck_rcols[i]),
                            skip_res != NULL ? " AND _sub._res_id <> $7" : "");

                        if (skip_res != NULL)
                        {
                            Oid   atypes[7] = {INT8OID, INT8OID, INT2ARRAYOID, OIDARRAYOID, BOOLARRAYOID, BOOLARRAYOID, TEXTOID};
                            Datum avals[7] = {
                                Int64GetDatum((int64) sub_tin),
                                Int64GetDatum((int64) sub_tout),
                                ck_atts[i], ck_colls[i], ck_descs[i], ck_nfirst[i],
                                CStringGetTextDatum(skip_res)
                            };
                            char  anulls[7] = {' ', ' ', ' ', ' ', ' ', ' ', ' '};
                            SPI_execute_with_args(sql.data, 7, atypes, avals, anulls, false, 0);
                        }
                        else
                        {
                            Oid   atypes[6] = {INT8OID, INT8OID, INT2ARRAYOID, OIDARRAYOID, BOOLARRAYOID, BOOLARRAYOID};
                            Datum avals[6] = {
                                Int64GetDatum((int64) sub_tin),
                                Int64GetDatum((int64) sub_tout),
                                ck_atts[i], ck_colls[i], ck_descs[i], ck_nfirst[i]
                            };
                            char  anulls[6] = {' ', ' ', ' ', ' ', ' ', ' '};
                            SPI_execute_with_args(sql.data, 6, atypes, avals, anulls, false, 0);
                        }
                        pfree(sql.data);
                    }
                }
            }
        }
        SPI_finish();
    }
    PG_FINALLY();
    {
        ambit_set_refreshing_keys(false);
        ambit_sys_exit(&sys_ctx);
    }
    PG_END_TRY();
}

void
ambit_refresh_all_sort_indexes(void)
{
    ambit_refresh_sort_indexes_for_subtree(0, (uint64) AMBIT_MAX_TIN);
}

/* ============================================================================
 * Gap Allocation under parent_id (with localized sibling re-spacing fallback)
 * ============================================================================ */
static inline int64
ambit_choose_interval_width(int64 parent_span, int64 tail, int64 min_needed, bool is_leaf_type)
{
    int64 target;
    int64 width;

    if (is_leaf_type && min_needed <= 2)
        return min_needed;

    target = parent_span / 4096;
    if (target < min_needed)
        target = min_needed;
    width = tail / 64;
    if (width > target)
        width = target;
    if (width < min_needed)
        width = min_needed;
    return width;
}

static void
ambit_allocate_interval_under(const char *parent_id, int64 min_needed, bool is_leaf_type,
                              int64 *out_tin, int64 *out_tout,
                              char *out_parent_type, size_t out_parent_type_len)
{
    int64         p_tin = 0;
    int64         p_tout = AMBIT_MAX_TIN;
    int64         max_tout = 0;
    int64         tail;
    int64         parent_span;
    int64         width;
    int           ret;
    int           attempt;
    TransactionId cur_xid = GetTopTransactionId();
    const char   *pkey = (parent_id != NULL) ? parent_id : "";
    int           i;

    if (out_parent_type && out_parent_type_len > 0)
        out_parent_type[0] = '\0';

    /*
     * Fast zero-SPI path: within the same transaction we already hold the
     * shared tree lock + per-parent exclusive advisory lock for parent_id.
     */
    for (i = 0; i < AMBIT_GAP_CACHE_SLOTS; i++)
    {
        AmbitParentGapCacheEntry *e = &g_gap_cache[i];
        if (e->valid && e->xid == cur_xid &&
            e->has_parent == (parent_id != NULL) &&
            strcmp(e->parent_id, pkey) == 0)
        {
            parent_span = e->p_tout - e->p_tin - 1;
            tail = (e->p_tout - 1) - e->max_tout;
            if (tail >= min_needed + 1)
            {
                width = ambit_choose_interval_width(parent_span, tail, min_needed, is_leaf_type);

                *out_tin = e->max_tout + 1;
                *out_tout = *out_tin + width - 1;
                if (*out_tout >= e->p_tout)
                    *out_tout = e->p_tout - 1;
                e->max_tout = *out_tout;

                if (out_parent_type && out_parent_type_len > 0)
                    strlcpy(out_parent_type, e->parent_type, out_parent_type_len);
                return;
            }
            /* Gap exhausted under this parent: invalidate and fall through to respace */
            e->valid = false;
            break;
        }
    }

    /*
     * Acquire shared whole-tree advisory lock (blocks full rebuilds while
     * allowing parallel inserts across distinct parents) + per-parent exclusive
     * advisory lock (serializes siblings under the same parent).
     */
    {
        const char *lock_key = (parent_id != NULL) ? parent_id : "__root__";
        Oid         ltypes[1] = {TEXTOID};
        Datum       lvals[1] = {CStringGetTextDatum(lock_key)};
        char        lnulls[1] = {' '};

        SPI_execute_with_args(
            "SELECT pg_catalog.pg_advisory_xact_lock_shared(1634558570, 0), "
            "       pg_catalog.pg_advisory_xact_lock(1634558569, pg_catalog.hashtext($1))",
            1, ltypes, lvals, lnulls, false, 1);
    }

    for (attempt = 0; attempt < 2; attempt++)
    {
        char ptype_buf[AMBIT_MAX_PRINCIPAL_LEN] = {0};

        if (parent_id != NULL)
        {
            Oid   atypes[1] = {TEXTOID};
            Datum avals[1] = {CStringGetTextDatum(parent_id)};
            char  anulls[1] = {' '};
            bool  isnull;

            ret = SPI_execute_with_args(
                "SELECT tin, tout, resource_type FROM ambit.resources WHERE id = $1",
                1, atypes, avals, anulls, false, 1);
            if (ret != SPI_OK_SELECT || SPI_processed != 1)
                ereport(ERROR,
                        (errcode(ERRCODE_FOREIGN_KEY_VIOLATION),
                         errmsg("ambit: parent resource \"%s\" not found", parent_id)));

            p_tin = DatumGetInt64(SPI_getbinval(SPI_tuptable->vals[0], SPI_tuptable->tupdesc, 1, &isnull));
            p_tout = DatumGetInt64(SPI_getbinval(SPI_tuptable->vals[0], SPI_tuptable->tupdesc, 2, &isnull));
            {
                Datum d = SPI_getbinval(SPI_tuptable->vals[0], SPI_tuptable->tupdesc, 3, &isnull);
                if (!isnull)
                {
                    char *s = TextDatumGetCString(d);
                    strlcpy(ptype_buf, s, sizeof(ptype_buf));
                    pfree(s);
                }
            }

            ret = SPI_execute_with_args(
                "SELECT COALESCE(pg_catalog.max(tout), $2) FROM ambit.resources "
                "WHERE parent_id = $1 AND tin > $2 AND tout < $3",
                3,
                (Oid[3]){TEXTOID, INT8OID, INT8OID},
                (Datum[3]){CStringGetTextDatum(parent_id), Int64GetDatum(p_tin), Int64GetDatum(p_tout)},
                (char[3]){' ', ' ', ' '},
                false, 1);
            max_tout = DatumGetInt64(SPI_getbinval(SPI_tuptable->vals[0], SPI_tuptable->tupdesc, 1, &isnull));
        }
        else
        {
            bool isnull;
            p_tin = 0;
            p_tout = AMBIT_MAX_TIN;
            ret = SPI_execute(
                "SELECT COALESCE(pg_catalog.max(tout), 0) FROM ambit.resources WHERE parent_id IS NULL",
                false, 1);
            max_tout = DatumGetInt64(SPI_getbinval(SPI_tuptable->vals[0], SPI_tuptable->tupdesc, 1, &isnull));
        }

        parent_span = p_tout - p_tin - 1;
        tail = (p_tout - 1) - max_tout;

        if (tail >= min_needed + 1)
        {
            AmbitParentGapCacheEntry *slot;

            width = ambit_choose_interval_width(parent_span, tail, min_needed, is_leaf_type);

            *out_tin = max_tout + 1;
            *out_tout = *out_tin + width - 1;
            if (*out_tout >= p_tout)
                *out_tout = p_tout - 1;

            slot = &g_gap_cache[g_gap_cache_next];
            g_gap_cache_next = (g_gap_cache_next + 1) % AMBIT_GAP_CACHE_SLOTS;
            slot->valid = true;
            slot->xid = cur_xid;
            slot->has_parent = (parent_id != NULL);
            strlcpy(slot->parent_id, pkey, sizeof(slot->parent_id));
            slot->p_tin = p_tin;
            slot->p_tout = p_tout;
            slot->max_tout = *out_tout;
            strlcpy(slot->parent_type, ptype_buf, sizeof(slot->parent_type));

            if (out_parent_type && out_parent_type_len > 0)
                strlcpy(out_parent_type, ptype_buf, out_parent_type_len);
            return;
        }

        /* Gap exhausted: try localized subtree respace first, else full rebuild */
        if (attempt == 0)
        {
            if (parent_id != NULL && parent_span >= 4 * (min_needed + 10))
            {
                /* Re-space parent's existing subtree into the first half of parent's span */
                int64 mid = p_tin + (parent_span / 2);
                ambit_assign_euler_dfs(parent_id, p_tin - 1, mid);
                /* Restore parent's own outer bounds [p_tin, p_tout] */
                ambit_set_in_tree_maintenance(true);
                SPI_execute_with_args(
                    "UPDATE ambit.resources SET tin = $1, tout = $2 WHERE id = $3",
                    3,
                    (Oid[3]){INT8OID, INT8OID, TEXTOID},
                    (Datum[3]){Int64GetDatum(p_tin), Int64GetDatum(p_tout), CStringGetTextDatum(parent_id)},
                    (char[3]){' ', ' ', ' '},
                    false, 0);
                ambit_set_in_tree_maintenance(false);
                ambit_refresh_sort_indexes_for_subtree((uint64) p_tin, (uint64) p_tout);
            }
            else
            {
                SPI_execute(
                    "SELECT pg_catalog.pg_advisory_xact_lock(1634558570, 1); "
                    "SELECT id FROM ambit_sys.state WHERE id = 1 FOR UPDATE",
                    false, 1);
                ambit_assign_euler_dfs(NULL, 0, AMBIT_MAX_TIN);
                ambit_refresh_all_sort_indexes();
            }
        }
    }

    ereport(ERROR,
            (errcode(ERRCODE_PROGRAM_LIMIT_EXCEEDED),
             errmsg("ambit: unable to allocate Euler interval under parent")));
}

static bool
ambit_type_edge_lookup(TransactionId cur_xid, CommandId cur_cid,
                       const char *resource_type, const char *parent_type,
                       bool *out_is_leaf)
{
    int i;
    for (i = 0; i < AMBIT_TYPE_CACHE_SLOTS; i++)
    {
        const AmbitTypeEdgeCacheEntry *e = &g_type_edge_cache[i];
        if (e->valid && e->xid == cur_xid && e->cid == cur_cid &&
            strcmp(e->resource_type, resource_type) == 0 &&
            strcmp(e->parent_type, parent_type) == 0)
        {
            if (out_is_leaf)
                *out_is_leaf = e->is_leaf_type;
            return true;
        }
    }
    return false;
}

static void
ambit_type_edge_cache_put(TransactionId cur_xid, CommandId cur_cid,
                          const char *resource_type, const char *parent_type,
                          bool is_leaf_type)
{
    AmbitTypeEdgeCacheEntry *slot = &g_type_edge_cache[g_type_edge_next];
    g_type_edge_next = (g_type_edge_next + 1) % AMBIT_TYPE_CACHE_SLOTS;
    slot->valid = true;
    slot->xid = cur_xid;
    slot->cid = cur_cid;
    strlcpy(slot->resource_type, resource_type, sizeof(slot->resource_type));
    strlcpy(slot->parent_type, parent_type, sizeof(slot->parent_type));
    slot->is_leaf_type = is_leaf_type;
}

void
ambit_create_resource_c(const char *res_id,
                        const char *parent_id,
                        const char *resource_type,
                        const char *name)
{
    AmbitSysCtx   sys_ctx;
    TransactionId cur_xid = GetTopTransactionId();
    CommandId     cur_cid = GetCurrentCommandId(false);

    ambit_sys_enter(&sys_ctx);
    PG_TRY();
    {
        int   ret;
        int64 new_tin = 0, new_tout = 0;
        char  parent_type[AMBIT_MAX_PRINCIPAL_LEN] = {0};
        bool  is_leaf_type = false;
        bool  type_validated = false;

        if (SPI_connect() != SPI_OK_CONNECT)
            elog(ERROR, "ambit: SPI_connect failed in create_resource_c");

        /* Check if we already know parent's type from g_gap_cache + type edge cache */
        {
            const char *pkey = (parent_id != NULL) ? parent_id : "";
            int         i;
            for (i = 0; i < AMBIT_GAP_CACHE_SLOTS; i++)
            {
                const AmbitParentGapCacheEntry *e = &g_gap_cache[i];
                if (e->valid && e->xid == cur_xid &&
                    e->has_parent == (parent_id != NULL) &&
                    strcmp(e->parent_id, pkey) == 0)
                {
                    if (ambit_type_edge_lookup(cur_xid, cur_cid, resource_type, e->parent_type, &is_leaf_type))
                        type_validated = true;
                    break;
                }
            }
        }

        if (!type_validated)
        {
            Oid   ttypes[1] = {TEXTOID};
            Datum tvals[1] = {CStringGetTextDatum(resource_type)};
            char  tnulls[1] = {' '};
            bool  isnull;

            /*
             * Validate resource_type exists AND determine whether it is a strict
             * leaf type (which safely gets minimal width = 2).
             *
             * A type is ONLY a strict leaf if:
             *   1. No resource_type explicitly lists $1 in allowed_parents, AND
             *   2. No unconstrained child type (allowed_parents = '{}') exists that
             *      isn't itself referenced as a parent type in another type's
             *      allowed_parents (schemas that leave allowed_parents = '{}' on
             *      child types mean "any parent allowed", so every type may acquire
             *      children and must allocate expandable Euler headroom).
             */
            ret = SPI_execute_with_args(
                "SELECT NOT EXISTS ("
                "  SELECT 1 FROM ambit.resource_types child "
                "  WHERE $1 = ANY(child.allowed_parents)"
                ") AND NOT EXISTS ("
                "  SELECT 1 FROM ambit.resource_types child "
                "  WHERE pg_catalog.cardinality(child.allowed_parents) = 0 "
                "    AND NOT EXISTS ("
                "      SELECT 1 FROM ambit.resource_types gc "
                "      WHERE child.id = ANY(gc.allowed_parents)"
                "    )"
                ") FROM ambit.resource_types WHERE id = $1",
                1, ttypes, tvals, tnulls, false, 1);

            if (ret != SPI_OK_SELECT || SPI_processed != 1)
                ereport(ERROR,
                        (errcode(ERRCODE_FOREIGN_KEY_VIOLATION),
                         errmsg("ambit: unknown resource_type \"%s\"", resource_type)));

            is_leaf_type = DatumGetBool(SPI_getbinval(SPI_tuptable->vals[0], SPI_tuptable->tupdesc, 1, &isnull));

            if (parent_id != NULL)
            {
                Oid   ptypes[2] = {TEXTOID, TEXTOID};
                Datum pvals[2] = {CStringGetTextDatum(parent_id), CStringGetTextDatum(resource_type)};
                char  pnulls[2] = {' ', ' '};
                bool  ok;

                ret = SPI_execute_with_args(
                    "SELECT (pg_catalog.cardinality(rt.allowed_parents) = 0 OR p.resource_type = ANY(rt.allowed_parents)), "
                    "       p.resource_type "
                    "FROM ambit.resources p, ambit.resource_types rt "
                    "WHERE p.id = $1 AND rt.id = $2",
                    2, ptypes, pvals, pnulls, false, 1);

                if (ret != SPI_OK_SELECT || SPI_processed != 1)
                    ereport(ERROR,
                            (errcode(ERRCODE_FOREIGN_KEY_VIOLATION),
                             errmsg("ambit: parent resource \"%s\" does not exist", parent_id)));

                ok = DatumGetBool(SPI_getbinval(SPI_tuptable->vals[0], SPI_tuptable->tupdesc, 1, &isnull));
                if (isnull || !ok)
                    ereport(ERROR,
                            (errcode(ERRCODE_CHECK_VIOLATION),
                             errmsg("ambit: resource_type \"%s\" is not allowed under parent \"%s\"",
                                    resource_type, parent_id)));
                {
                    Datum d = SPI_getbinval(SPI_tuptable->vals[0], SPI_tuptable->tupdesc, 2, &isnull);
                    if (!isnull)
                    {
                        char *s = TextDatumGetCString(d);
                        strlcpy(parent_type, s, sizeof(parent_type));
                        pfree(s);
                    }
                }
            }

            ambit_type_edge_cache_put(cur_xid, cur_cid, resource_type, parent_type, is_leaf_type);
        }

        /* Allocate Euler interval (minimal width=2 for leaf types; tail/64 for internal types) */
        ambit_allocate_interval_under(parent_id, 2, is_leaf_type, &new_tin, &new_tout,
                                      parent_type, sizeof(parent_type));

        {
            Oid   itypes[6] = {TEXTOID, TEXTOID, TEXTOID, TEXTOID, INT8OID, INT8OID};
            Datum ivals[6];
            char  inulls[6] = {' ', ' ', ' ', ' ', ' ', ' '};

            ivals[0] = CStringGetTextDatum(res_id);
            if (parent_id != NULL)
                ivals[1] = CStringGetTextDatum(parent_id);
            else
            {
                ivals[1] = (Datum) 0;
                inulls[1] = 'n';
            }
            ivals[2] = CStringGetTextDatum(resource_type);
            ivals[3] = CStringGetTextDatum(name != NULL ? name : "");
            ivals[4] = Int64GetDatum(new_tin);
            ivals[5] = Int64GetDatum(new_tout);

            ret = SPI_execute_with_args(
                "INSERT INTO ambit.resources (id, parent_id, resource_type, name, is_active, tin, tout) "
                "VALUES ($1, $2, $3, $4, true, $5, $6)",
                6, itypes, ivals, inulls, false, 0);

            if (ret != SPI_OK_INSERT)
                elog(ERROR, "ambit: failed to insert resource \"%s\"", res_id);
        }

        /* Record hint so ambit.make_key() builds the GiST key in C with zero SPI */
        g_last_created.valid = true;
        g_last_created.xid = cur_xid;
        strlcpy(g_last_created.res_id, res_id, sizeof(g_last_created.res_id));
        g_last_created.has_parent = (parent_id != NULL);
        if (parent_id != NULL)
            strlcpy(g_last_created.parent_id, parent_id, sizeof(g_last_created.parent_id));
        else
            g_last_created.parent_id[0] = '\0';
        g_last_created.tin = (uint64) new_tin;

        SPI_finish();
    }
    PG_FINALLY();
    {
        ambit_sys_exit(&sys_ctx);
    }
    PG_END_TRY();
}

Datum
ambit_create_resource(PG_FUNCTION_ARGS)
{
    char *res_id;
    char *parent_id = NULL;
    char *resource_type;
    char *name = "";

    ambit_require_admin("ambit.create_resource");

    if (PG_ARGISNULL(0) || PG_ARGISNULL(2))
        ereport(ERROR,
                (errcode(ERRCODE_INVALID_PARAMETER_VALUE),
                 errmsg("ambit.create_resource(): id and resource_type cannot be NULL")));

    res_id = text_to_cstring(PG_GETARG_TEXT_PP(0));
    if (!PG_ARGISNULL(1))
        parent_id = text_to_cstring(PG_GETARG_TEXT_PP(1));
    resource_type = text_to_cstring(PG_GETARG_TEXT_PP(2));
    if (!PG_ARGISNULL(3))
        name = text_to_cstring(PG_GETARG_TEXT_PP(3));

    ambit_create_resource_c(res_id, parent_id, resource_type, name);

    PG_RETURN_TEXT_P(cstring_to_text(res_id));
}

Datum
ambit_rebuild_euler_tree(PG_FUNCTION_ARGS)
{
    AmbitSysCtx sys_ctx;

    ambit_require_admin("ambit.rebuild_euler_tree");

    ambit_sys_enter(&sys_ctx);
    PG_TRY();
    {
        if (SPI_connect() != SPI_OK_CONNECT)
            elog(ERROR, "ambit: SPI_connect failed in rebuild_euler_tree");

        SPI_execute("SELECT pg_catalog.pg_advisory_xact_lock(1634558570, 0)", false, 1);
        SPI_execute("SELECT id FROM ambit_sys.state WHERE id = 1 FOR UPDATE", false, 1);
        ambit_assign_euler_dfs(NULL, 0, AMBIT_MAX_TIN);
        SPI_finish();
    }
    PG_FINALLY();
    {
        ambit_sys_exit(&sys_ctx);
    }
    PG_END_TRY();

    ambit_refresh_all_sort_indexes();
    ambit_intervals_xact_reset();
    PG_RETURN_VOID();
}

/* ============================================================================
 * Trigger on ambit.resources for parent_id moves & is_active updates
 * ============================================================================ */
Datum
ambit_resources_trigger(PG_FUNCTION_ARGS)
{
    TriggerData *trigdata = (TriggerData *) fcinfo->context;
    TupleDesc    tupdesc;
    HeapTuple    oldtuple;
    HeapTuple    newtuple;
    bool         old_p_null, new_p_null;
    Datum        old_p_d, new_p_d;
    bool         parent_changed = false;
    bool         old_act_null, new_act_null;
    bool         old_act, new_act;
    bool         active_changed = false;

    if (!CALLED_AS_TRIGGER(fcinfo))
        elog(ERROR, "ambit_resources_trigger: not called by trigger manager");

    /* Verify this trigger is attached strictly to ambit.resources */
    {
        Oid ambit_nsp = get_namespace_oid("ambit", true);
        Oid expected_relid = OidIsValid(ambit_nsp)
                                 ? get_relname_relid("resources", ambit_nsp)
                                 : InvalidOid;

        if (!OidIsValid(expected_relid) || trigdata->tg_relation->rd_id != expected_relid)
            ereport(ERROR,
                    (errcode(ERRCODE_INSUFFICIENT_PRIVILEGE),
                     errmsg("ambit_sys.resources_after_trigger() may only be attached to ambit.resources")));
    }

    if (ambit_is_in_tree_maintenance())
        return PointerGetDatum(trigdata->tg_newtuple);

    tupdesc = trigdata->tg_relation->rd_att;
    oldtuple = trigdata->tg_trigtuple;
    newtuple = trigdata->tg_newtuple;

    old_p_d = SPI_getbinval(oldtuple, tupdesc, SPI_fnumber(tupdesc, "parent_id"), &old_p_null);
    new_p_d = SPI_getbinval(newtuple, tupdesc, SPI_fnumber(tupdesc, "parent_id"), &new_p_null);

    if (old_p_null != new_p_null)
        parent_changed = true;
    else if (!old_p_null)
    {
        char *op = TextDatumGetCString(old_p_d);
        char *np = TextDatumGetCString(new_p_d);
        if (strcmp(op, np) != 0)
            parent_changed = true;
        pfree(op);
        pfree(np);
    }

    old_act = DatumGetBool(SPI_getbinval(oldtuple, tupdesc, SPI_fnumber(tupdesc, "is_active"), &old_act_null));
    new_act = DatumGetBool(SPI_getbinval(newtuple, tupdesc, SPI_fnumber(tupdesc, "is_active"), &new_act_null));
    if (old_act != new_act)
        active_changed = true;

    if (!parent_changed && !active_changed)
        return PointerGetDatum(newtuple);

    {
        AmbitSysCtx sys_ctx;

        ambit_sys_enter(&sys_ctx);
        PG_TRY();
        {
            if (SPI_connect() != SPI_OK_CONNECT)
                elog(ERROR, "ambit: SPI_connect failed in resources trigger");

            if (parent_changed)
            {
                bool   isnull;
                char  *res_id = TextDatumGetCString(
                    SPI_getbinval(newtuple, tupdesc, SPI_fnumber(tupdesc, "id"), &isnull));
                int64  old_tin = DatumGetInt64(
                    SPI_getbinval(oldtuple, tupdesc, SPI_fnumber(tupdesc, "tin"), &isnull));
                int64  old_tout = DatumGetInt64(
                    SPI_getbinval(oldtuple, tupdesc, SPI_fnumber(tupdesc, "tout"), &isnull));
                char  *new_parent = new_p_null ? NULL : TextDatumGetCString(new_p_d);
                int64  sub_count = 1;
                int64  new_tin = 0, new_tout = 0;

                /* Cycle detection */
                if (new_parent != NULL)
                {
                    int   ret;
                    int64 np_tin;
                    if (strcmp(new_parent, res_id) == 0)
                        ereport(ERROR,
                                (errcode(ERRCODE_CHECK_VIOLATION),
                                 errmsg("ambit: resource \"%s\" cannot be its own parent", res_id)));

                    ret = SPI_execute_with_args(
                        "SELECT tin FROM ambit.resources WHERE id = $1",
                        1, (Oid[1]){TEXTOID}, (Datum[1]){CStringGetTextDatum(new_parent)}, (char[1]){' '},
                        false, 1);
                    if (ret != SPI_OK_SELECT || SPI_processed != 1)
                        ereport(ERROR,
                                (errcode(ERRCODE_FOREIGN_KEY_VIOLATION),
                                 errmsg("ambit: target parent \"%s\" does not exist", new_parent)));

                    np_tin = DatumGetInt64(SPI_getbinval(SPI_tuptable->vals[0], SPI_tuptable->tupdesc, 1, &isnull));
                    if (np_tin >= old_tin && np_tin <= old_tout)
                        ereport(ERROR,
                                (errcode(ERRCODE_CHECK_VIOLATION),
                                 errmsg("ambit: moving \"%s\" under descendant \"%s\" would create a cycle",
                                        res_id, new_parent)));
                }

                /* Count nodes in subtree (bounded on both sides for tin_tout_idx range scan) */
                {
                    int ret = SPI_execute_with_args(
                        "SELECT pg_catalog.count(*) FROM ambit.resources WHERE tin >= $1 AND tin <= $2 AND tout <= $2",
                        2, (Oid[2]){INT8OID, INT8OID},
                        (Datum[2]){Int64GetDatum(old_tin), Int64GetDatum(old_tout)},
                        (char[2]){' ', ' '}, false, 1);
                    if (ret == SPI_OK_SELECT && SPI_processed == 1)
                        sub_count = DatumGetInt64(SPI_getbinval(SPI_tuptable->vals[0], SPI_tuptable->tupdesc, 1, &isnull));
                }

                ambit_invalidate_tree_caches();
                ambit_allocate_interval_under(new_parent, 2 * sub_count + 4, false, &new_tin, &new_tout, NULL, 0);
                ambit_assign_euler_dfs(res_id, new_tin - 1, new_tout + 1);

                /* Refresh GiST sort indexes for moved subtree */
                ambit_refresh_sort_indexes_for_subtree((uint64) new_tin, (uint64) new_tout);
            }
            else if (active_changed)
            {
                ambit_bump_tree_version();
                ambit_intervals_xact_reset();
            }

            SPI_finish();
        }
        PG_FINALLY();
        {
            ambit_sys_exit(&sys_ctx);
        }
        PG_END_TRY();
    }

    ambit_intervals_xact_reset();
    return PointerGetDatum(newtuple);
}
