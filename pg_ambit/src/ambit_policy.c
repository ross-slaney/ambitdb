/*
 * Copyright (c) 2026 Genius Technology, Inc.
 * SPDX-License-Identifier: AGPL-3.0-only OR LicenseRef-AmbitDB-Commercial
 */
#include "ambit.h"

#include "catalog/pg_type.h"
#include "commands/trigger.h"
#include "utils/array.h"
#include "utils/datum.h"
#include "utils/jsonb.h"
#include "utils/lsyscache.h"
#include "utils/rel.h"

PG_FUNCTION_INFO_V1(ambit_enforce_insert);
PG_FUNCTION_INFO_V1(ambit_enforce_update);
PG_FUNCTION_INFO_V1(ambit_enforce_delete);
PG_FUNCTION_INFO_V1(ambit_enforce_delete_after);
PG_FUNCTION_INFO_V1(ambit_maint_indexed_table);
PG_FUNCTION_INFO_V1(ambit_maint_indexed_delete_after);
PG_FUNCTION_INFO_V1(ambit_run);
PG_FUNCTION_INFO_V1(ambit_action_grant);
PG_FUNCTION_INFO_V1(ambit_action_revoke);
PG_FUNCTION_INFO_V1(ambit_action_list_grants);
PG_FUNCTION_INFO_V1(ambit_action_create_resource);
PG_FUNCTION_INFO_V1(ambit_action_move_resource);
PG_FUNCTION_INFO_V1(ambit_action_set_resource_active);
PG_FUNCTION_INFO_V1(ambit_action_update_resource_name);
PG_FUNCTION_INFO_V1(ambit_action_upsert_principal);
PG_FUNCTION_INFO_V1(ambit_action_add_group_member);
PG_FUNCTION_INFO_V1(ambit_action_remove_group_member);
PG_FUNCTION_INFO_V1(ambit_action_upsert_role);
PG_FUNCTION_INFO_V1(ambit_action_delete_role);
PG_FUNCTION_INFO_V1(ambit_action_query_grants);
PG_FUNCTION_INFO_V1(ambit_action_list_group_members);
PG_FUNCTION_INFO_V1(ambit_action_list_principals);
PG_FUNCTION_INFO_V1(ambit_action_list_roles);
PG_FUNCTION_INFO_V1(ambit_action_list_resources);
PG_FUNCTION_INFO_V1(ambit_action_get_subtree_resource_ids);
PG_FUNCTION_INFO_V1(ambit_action_revoke_grants);

#define AMBIT_MAX_COL_ACTIONS 16

typedef struct AmbitTablePolicy
{
    bool  found;
    char  resource_column[NAMEDATALEN];
    char  resource_type[AMBIT_MAX_PRINCIPAL_LEN];
    bool  owns_resource;
    bool  has_parent_column;
    char  parent_column[NAMEDATALEN];
    bool  has_parent_table;
    Oid   parent_table;
    char  select_permission[AMBIT_MAX_PRINCIPAL_LEN];
    bool  has_insert_permission;
    char  insert_permission[AMBIT_MAX_PRINCIPAL_LEN];
    bool  has_delete_permission;
    char  delete_permission[AMBIT_MAX_PRINCIPAL_LEN];
    bool  has_update_default_permission;
    char  update_default_permission[AMBIT_MAX_PRINCIPAL_LEN];
    bool  has_creator_role;
    char  creator_role_key[AMBIT_MAX_PRINCIPAL_LEN];
    bool  has_owner_column;
    char  owner_column[NAMEDATALEN];
    bool  has_created_by_column;
    char  created_by_column[NAMEDATALEN];
} AmbitTablePolicy;

typedef struct AmbitColPolicy
{
    char col_name[NAMEDATALEN];
    char mode[32]; /* permission | immutable | action_only */
    bool has_update_perm;
    char update_perm[AMBIT_MAX_PRINCIPAL_LEN];
    int  n_action_keys;
    char action_keys[AMBIT_MAX_COL_ACTIONS][AMBIT_MAX_ACTION_LEN];
} AmbitColPolicy;

/* ============================================================================
 * Per-command C metadata & parent-lookup caches (cleared on xact/subxact/principal reset)
 * ============================================================================ */
#define AMBIT_TPOL_CACHE_SLOTS  8
#define AMBIT_CPOL_CACHE_SLOTS  8
#define AMBIT_PMETA_CACHE_SLOTS 8
#define AMBIT_PRES_CACHE_SLOTS  32

typedef struct AmbitTPolCacheEntry
{
    bool             valid;
    TransactionId    xid;
    CommandId        cid;
    Oid              relid;
    AmbitTablePolicy pol;
} AmbitTPolCacheEntry;

typedef struct AmbitCPolCacheEntry
{
    bool            valid;
    TransactionId   xid;
    CommandId       cid;
    Oid             relid;
    int             n_pols;
    AmbitColPolicy *pols; /* allocated in TopTransactionContext */
} AmbitCPolCacheEntry;

typedef struct AmbitPMetaCacheEntry
{
    bool          valid;
    TransactionId xid;
    CommandId     cid;
    Oid           parent_table;
    bool          found;
    char          tbl_name[NAMEDATALEN * 2 + 8];
    char          res_col[NAMEDATALEN];
    char          pk_col[NAMEDATALEN];
} AmbitPMetaCacheEntry;

typedef struct AmbitPResCacheEntry
{
    bool          valid;
    TransactionId xid;
    CommandId     cid;
    Oid           parent_table;
    Oid           role_oid;
    bool          check_rls;
    Oid           val_type;
    char          val_key[128];
    bool          found;
    char          res_id[AMBIT_MAX_PRINCIPAL_LEN];
} AmbitPResCacheEntry;

static AmbitTPolCacheEntry  g_tpol_cache[AMBIT_TPOL_CACHE_SLOTS];
static int                  g_tpol_next = 0;
static AmbitCPolCacheEntry  g_cpol_cache[AMBIT_CPOL_CACHE_SLOTS];
static int                  g_cpol_next = 0;
static AmbitPMetaCacheEntry g_pmeta_cache[AMBIT_PMETA_CACHE_SLOTS];
static int                  g_pmeta_next = 0;
static AmbitPResCacheEntry  g_pres_cache[AMBIT_PRES_CACHE_SLOTS];
static int                  g_pres_next = 0;

void
ambit_policy_xact_reset(void)
{
    memset(g_tpol_cache, 0, sizeof(g_tpol_cache));
    g_tpol_next = 0;
    memset(g_cpol_cache, 0, sizeof(g_cpol_cache));
    g_cpol_next = 0;
    memset(g_pmeta_cache, 0, sizeof(g_pmeta_cache));
    g_pmeta_next = 0;
    memset(g_pres_cache, 0, sizeof(g_pres_cache));
    g_pres_next = 0;
}

static void
ambit_col_policy_add_action(AmbitColPolicy *cp, const char *act)
{
    int i;

    if (act == NULL || act[0] == '\0')
        return;

    for (i = 0; i < cp->n_action_keys; i++)
    {
        if (strcmp(cp->action_keys[i], act) == 0)
            return;
    }

    if (cp->n_action_keys < AMBIT_MAX_COL_ACTIONS)
    {
        strlcpy(cp->action_keys[cp->n_action_keys], act, AMBIT_MAX_ACTION_LEN);
        cp->n_action_keys++;
    }
}

static bool
ambit_col_policy_matches_action(const AmbitColPolicy *cp, const char *active_action)
{
    int i;

    if (active_action == NULL || active_action[0] == '\0')
        return false;

    for (i = 0; i < cp->n_action_keys; i++)
    {
        if (strcmp(cp->action_keys[i], active_action) == 0)
            return true;
    }
    return false;
}

static void
ambit_load_table_policy(Oid relid, AmbitTablePolicy *pol)
{
    AmbitSysCtx   sys_ctx;
    TransactionId cur_xid = GetTopTransactionIdIfAny();
    CommandId     cur_cid = GetCurrentCommandId(false);
    int           i;

    for (i = 0; i < AMBIT_TPOL_CACHE_SLOTS; i++)
    {
        const AmbitTPolCacheEntry *e = &g_tpol_cache[i];
        if (e->valid && e->xid == cur_xid && e->cid == cur_cid && e->relid == relid)
        {
            *pol = e->pol;
            return;
        }
    }

    memset(pol, 0, sizeof(*pol));

    ambit_sys_enter(&sys_ctx);
    PG_TRY();
    {
        Oid   argtypes[1] = {REGCLASSOID};
        Datum argvals[1] = {ObjectIdGetDatum(relid)};
        char  argnulls[1] = {' '};
        Oid   ambit_nsp = get_namespace_oid("ambit", true);
        Oid   tp_relid = OidIsValid(ambit_nsp) ? get_relname_relid("table_policies", ambit_nsp) : InvalidOid;
        bool  has_cb_col = (OidIsValid(tp_relid) && get_attnum(tp_relid, "created_by_column") != InvalidAttrNumber);
        int   ret;

        if (SPI_connect() != SPI_OK_CONNECT)
            elog(ERROR, "ambit: SPI_connect failed in load_table_policy");

        if (has_cb_col)
        {
            ret = SPI_execute_with_args(
                "SELECT resource_column, resource_type, owns_resource, "
                "       parent_column, parent_table, select_permission, "
                "       insert_permission, delete_permission, update_default_permission, "
                "       creator_role_key, owner_column, created_by_column "
                "FROM ambit.table_policies WHERE table_regclass = $1",
                1, argtypes, argvals, argnulls, true, 1);
        }
        else
        {
            ret = SPI_execute_with_args(
                "SELECT resource_column, resource_type, owns_resource, "
                "       parent_column, parent_table, select_permission, "
                "       insert_permission, delete_permission, update_default_permission, "
                "       creator_role_key, owner_column "
                "FROM ambit.table_policies WHERE table_regclass = $1",
                1, argtypes, argvals, argnulls, true, 1);
        }

        if (ret == SPI_OK_SELECT && SPI_processed == 1)
        {
            HeapTuple tup = SPI_tuptable->vals[0];
            TupleDesc td = SPI_tuptable->tupdesc;
            bool      isnull;
            Datum     d;
            char     *s;

            pol->found = true;

            d = SPI_getbinval(tup, td, 1, &isnull);
            if (!isnull) { s = TextDatumGetCString(d); strlcpy(pol->resource_column, s, sizeof(pol->resource_column)); pfree(s); }

            d = SPI_getbinval(tup, td, 2, &isnull);
            if (!isnull) { s = TextDatumGetCString(d); strlcpy(pol->resource_type, s, sizeof(pol->resource_type)); pfree(s); }

            d = SPI_getbinval(tup, td, 3, &isnull);
            pol->owns_resource = (!isnull && DatumGetBool(d));

            d = SPI_getbinval(tup, td, 4, &isnull);
            if (!isnull) { s = TextDatumGetCString(d); strlcpy(pol->parent_column, s, sizeof(pol->parent_column)); pol->has_parent_column = true; pfree(s); }

            d = SPI_getbinval(tup, td, 5, &isnull);
            if (!isnull) { pol->parent_table = DatumGetObjectId(d); pol->has_parent_table = OidIsValid(pol->parent_table); }

            d = SPI_getbinval(tup, td, 6, &isnull);
            if (!isnull) { s = TextDatumGetCString(d); strlcpy(pol->select_permission, s, sizeof(pol->select_permission)); pfree(s); }

            d = SPI_getbinval(tup, td, 7, &isnull);
            if (!isnull) { s = TextDatumGetCString(d); strlcpy(pol->insert_permission, s, sizeof(pol->insert_permission)); pol->has_insert_permission = true; pfree(s); }

            d = SPI_getbinval(tup, td, 8, &isnull);
            if (!isnull) { s = TextDatumGetCString(d); strlcpy(pol->delete_permission, s, sizeof(pol->delete_permission)); pol->has_delete_permission = true; pfree(s); }

            d = SPI_getbinval(tup, td, 9, &isnull);
            if (!isnull) { s = TextDatumGetCString(d); strlcpy(pol->update_default_permission, s, sizeof(pol->update_default_permission)); pol->has_update_default_permission = true; pfree(s); }

            d = SPI_getbinval(tup, td, 10, &isnull);
            if (!isnull) { s = TextDatumGetCString(d); strlcpy(pol->creator_role_key, s, sizeof(pol->creator_role_key)); pol->has_creator_role = (pol->creator_role_key[0] != '\0'); pfree(s); }

            d = SPI_getbinval(tup, td, 11, &isnull);
            if (!isnull) { s = TextDatumGetCString(d); strlcpy(pol->owner_column, s, sizeof(pol->owner_column)); pol->has_owner_column = (pol->owner_column[0] != '\0'); pfree(s); }

            if (has_cb_col)
            {
                d = SPI_getbinval(tup, td, 12, &isnull);
                if (!isnull) { s = TextDatumGetCString(d); strlcpy(pol->created_by_column, s, sizeof(pol->created_by_column)); pol->has_created_by_column = (pol->created_by_column[0] != '\0'); pfree(s); }
            }
        }
        SPI_finish();
    }
    PG_FINALLY();
    {
        ambit_sys_exit(&sys_ctx);
    }
    PG_END_TRY();

    {
        AmbitTPolCacheEntry *slot = &g_tpol_cache[g_tpol_next];
        g_tpol_next = (g_tpol_next + 1) % AMBIT_TPOL_CACHE_SLOTS;
        slot->valid = true;
        slot->xid = cur_xid;
        slot->cid = cur_cid;
        slot->relid = relid;
        slot->pol = *pol;
    }
}

bool
ambit_is_protected_table(Oid relid)
{
    AmbitSysCtx sys_ctx;
    bool        found = false;

    if (!OidIsValid(relid))
        return false;

    ambit_sys_enter(&sys_ctx);
    PG_TRY();
    {
        int ret;
        if (SPI_connect() != SPI_OK_CONNECT)
            elog(ERROR, "ambit: SPI_connect failed in is_protected_table");

        ret = SPI_execute_with_args(
            "SELECT 1 FROM ambit.table_policies WHERE table_regclass = $1",
            1, (Oid[1]){REGCLASSOID}, (Datum[1]){ObjectIdGetDatum(relid)}, (char[1]){' '},
            true, 1);
        if (ret == SPI_OK_SELECT && SPI_processed == 1)
            found = true;

        SPI_finish();
    }
    PG_FINALLY();
    {
        ambit_sys_exit(&sys_ctx);
    }
    PG_END_TRY();

    return found;
}

static void
ambit_load_column_policies(Oid relid, AmbitColPolicy **out_pols, int *out_n)
{
    AmbitSysCtx   sys_ctx;
    MemoryContext caller_cxt = CurrentMemoryContext;
    TransactionId cur_xid = GetTopTransactionIdIfAny();
    CommandId     cur_cid = GetCurrentCommandId(false);
    int           idx;

    *out_pols = NULL;
    *out_n = 0;

    for (idx = 0; idx < AMBIT_CPOL_CACHE_SLOTS; idx++)
    {
        const AmbitCPolCacheEntry *e = &g_cpol_cache[idx];
        if (e->valid && e->xid == cur_xid && e->cid == cur_cid && e->relid == relid)
        {
            *out_n = e->n_pols;
            if (e->n_pols > 0 && e->pols != NULL)
            {
                *out_pols = (AmbitColPolicy *) MemoryContextAlloc(
                    caller_cxt, sizeof(AmbitColPolicy) * e->n_pols);
                memcpy(*out_pols, e->pols, sizeof(AmbitColPolicy) * e->n_pols);
            }
            return;
        }
    }

    ambit_sys_enter(&sys_ctx);
    PG_TRY();
    {
        int ret;
        if (SPI_connect() != SPI_OK_CONNECT)
            elog(ERROR, "ambit: SPI_connect failed in load_column_policies");

        ret = SPI_execute_with_args(
            "SELECT column_name, mode, update_permission, action_key, action_keys "
            "FROM ambit.column_policies WHERE table_regclass = $1",
            1, (Oid[1]){REGCLASSOID}, (Datum[1]){ObjectIdGetDatum(relid)}, (char[1]){' '},
            true, 0);

        if (ret == SPI_OK_SELECT && SPI_processed > 0)
        {
            uint64          i;
            AmbitColPolicy *pols;

            *out_n = (int) SPI_processed;
            pols = (AmbitColPolicy *) MemoryContextAllocZero(
                caller_cxt, sizeof(AmbitColPolicy) * (*out_n));
            *out_pols = pols;

            for (i = 0; i < SPI_processed; i++)
            {
                HeapTuple t = SPI_tuptable->vals[i];
                TupleDesc td = SPI_tuptable->tupdesc;
                bool      isnull;
                Datum     d;
                char     *s;

                d = SPI_getbinval(t, td, 1, &isnull);
                if (!isnull) { s = TextDatumGetCString(d); strlcpy(pols[i].col_name, s, NAMEDATALEN); pfree(s); }

                d = SPI_getbinval(t, td, 2, &isnull);
                if (!isnull) { s = TextDatumGetCString(d); strlcpy(pols[i].mode, s, sizeof(pols[i].mode)); pfree(s); }

                d = SPI_getbinval(t, td, 3, &isnull);
                if (!isnull) { s = TextDatumGetCString(d); strlcpy(pols[i].update_perm, s, sizeof(pols[i].update_perm)); pols[i].has_update_perm = true; pfree(s); }

                d = SPI_getbinval(t, td, 4, &isnull);
                if (!isnull)
                {
                    s = TextDatumGetCString(d);
                    ambit_col_policy_add_action(&pols[i], s);
                    pfree(s);
                }

                d = SPI_getbinval(t, td, 5, &isnull);
                if (!isnull)
                {
                    ArrayType *arr = DatumGetArrayTypeP(d);
                    Datum     *elems = NULL;
                    bool      *nulls = NULL;
                    int        nelems = 0;
                    int        j;

                    deconstruct_array(arr, TEXTOID, -1, false, TYPALIGN_INT,
                                      &elems, &nulls, &nelems);
                    for (j = 0; j < nelems; j++)
                    {
                        if (!nulls[j])
                        {
                            s = TextDatumGetCString(elems[j]);
                            ambit_col_policy_add_action(&pols[i], s);
                            pfree(s);
                        }
                    }
                    if (elems) pfree(elems);
                    if (nulls) pfree(nulls);
                }
            }
        }
        SPI_finish();
    }
    PG_FINALLY();
    {
        ambit_sys_exit(&sys_ctx);
    }
    PG_END_TRY();

    if (TopTransactionContext != NULL)
    {
        AmbitCPolCacheEntry *slot = &g_cpol_cache[g_cpol_next];
        g_cpol_next = (g_cpol_next + 1) % AMBIT_CPOL_CACHE_SLOTS;
        slot->valid = true;
        slot->xid = cur_xid;
        slot->cid = cur_cid;
        slot->relid = relid;
        slot->n_pols = *out_n;
        if (*out_n > 0 && *out_pols != NULL)
        {
            slot->pols = (AmbitColPolicy *) MemoryContextAlloc(
                TopTransactionContext, sizeof(AmbitColPolicy) * (*out_n));
            memcpy(slot->pols, *out_pols, sizeof(AmbitColPolicy) * (*out_n));
        }
        else
        {
            slot->pols = NULL;
        }
    }
}

/*
 * Check whether a non-NULL incoming column value matches the column's declared
 * SQL default expression. Returns true only when the column has a declared
 * default AND evaluating that default produces a value equal to incoming_val.
 */
static bool
ambit_value_matches_column_default(Oid relid, AttrNumber attnum,
                                   Oid atttypid, Datum incoming_val)
{
    AmbitSysCtx sys_ctx;
    bool        matches = false;

    ambit_sys_enter(&sys_ctx);
    PG_TRY();
    {
        int   ret;
        char *def_expr = NULL;

        if (SPI_connect() != SPI_OK_CONNECT)
            elog(ERROR, "ambit: SPI_connect failed in value_matches_column_default");

        ret = SPI_execute_with_args(
            "SELECT pg_catalog.pg_get_expr(adbin, adrelid) "
            "FROM pg_catalog.pg_attrdef "
            "WHERE adrelid = $1 AND adnum = $2",
            2,
            (Oid[2]){OIDOID, INT2OID},
            (Datum[2]){ObjectIdGetDatum(relid), Int16GetDatum(attnum)},
            (char[2]){' ', ' '},
            true, 1);

        if (ret == SPI_OK_SELECT && SPI_processed == 1)
        {
            bool  isnull;
            Datum d = SPI_getbinval(SPI_tuptable->vals[0], SPI_tuptable->tupdesc, 1, &isnull);
            if (!isnull)
                def_expr = TextDatumGetCString(d);
        }

        if (def_expr != NULL)
        {
            StringInfoData sql;
            initStringInfo(&sql);
            appendStringInfo(&sql, "SELECT ((%s) IS NOT DISTINCT FROM $1)", def_expr);

            ret = SPI_execute_with_args(sql.data,
                                        1,
                                        (Oid[1]){atttypid},
                                        (Datum[1]){incoming_val},
                                        (char[1]){' '},
                                        true, 1);
            if (ret == SPI_OK_SELECT && SPI_processed == 1)
            {
                bool  isnull;
                Datum d = SPI_getbinval(SPI_tuptable->vals[0], SPI_tuptable->tupdesc, 1, &isnull);
                if (!isnull && DatumGetBool(d))
                    matches = true;
            }
            pfree(sql.data);
            pfree(def_expr);
        }

        SPI_finish();
    }
    PG_FINALLY();
    {
        ambit_sys_exit(&sys_ctx);
    }
    PG_END_TRY();

    return matches;
}

/*
 * Resolve parent table's resource_id given a parent key value.
 * If check_rls is true, queries parent_table as the current caller (enforcing RLS).
 * Returns palloc'd string in caller's context, or NULL if not found / invisible.
 */
static char *
ambit_resolve_parent_resource(Oid parent_table, Datum parent_val, Oid parent_val_type,
                              bool check_rls)
{
    char          parent_res_col[NAMEDATALEN] = "resource_id";
    char          parent_pk_col[NAMEDATALEN] = "id";
    char          parent_tbl_buf[NAMEDATALEN * 2 + 8] = {0};
    bool          meta_found = false;
    bool          meta_hit = false;
    char         *result = NULL;
    AmbitSysCtx   sys_ctx;
    MemoryContext caller_cxt = CurrentMemoryContext;
    TransactionId cur_xid = GetTopTransactionIdIfAny();
    CommandId     cur_cid = GetCurrentCommandId(false);
    Oid           cur_role = GetOuterUserId();
    char          val_key_buf[128] = {0};
    bool          has_val_key = false;
    int           i;

    /* Fast key serialization for common PK types (int8/int4/text) */
    if (parent_val_type == INT8OID)
    {
        snprintf(val_key_buf, sizeof(val_key_buf), "%lld", (long long) DatumGetInt64(parent_val));
        has_val_key = true;
    }
    else if (parent_val_type == INT4OID)
    {
        snprintf(val_key_buf, sizeof(val_key_buf), "%d", (int) DatumGetInt32(parent_val));
        has_val_key = true;
    }
    else if (parent_val_type == TEXTOID || parent_val_type == VARCHAROID)
    {
        char *s = TextDatumGetCString(parent_val);
        if (strlen(s) < sizeof(val_key_buf))
        {
            strlcpy(val_key_buf, s, sizeof(val_key_buf));
            has_val_key = true;
        }
        pfree(s);
    }

    if (has_val_key)
    {
        for (i = 0; i < AMBIT_PRES_CACHE_SLOTS; i++)
        {
            const AmbitPResCacheEntry *e = &g_pres_cache[i];
            if (e->valid && e->xid == cur_xid && e->cid == cur_cid &&
                e->parent_table == parent_table && e->role_oid == cur_role &&
                e->check_rls == check_rls && e->val_type == parent_val_type &&
                strcmp(e->val_key, val_key_buf) == 0)
            {
                return e->found ? MemoryContextStrdup(caller_cxt, e->res_id) : NULL;
            }
        }
    }

    /* Check per-command parent table metadata cache */
    for (i = 0; i < AMBIT_PMETA_CACHE_SLOTS; i++)
    {
        const AmbitPMetaCacheEntry *e = &g_pmeta_cache[i];
        if (e->valid && e->xid == cur_xid && e->cid == cur_cid && e->parent_table == parent_table)
        {
            meta_hit = true;
            meta_found = e->found;
            if (meta_found)
            {
                strlcpy(parent_tbl_buf, e->tbl_name, sizeof(parent_tbl_buf));
                strlcpy(parent_res_col, e->res_col, sizeof(parent_res_col));
                strlcpy(parent_pk_col, e->pk_col, sizeof(parent_pk_col));
            }
            break;
        }
    }

    if (!meta_hit)
    {
        /* Look up parent table's schema-qualified name, resource_column & PK column via sys */
        ambit_sys_enter(&sys_ctx);
        PG_TRY();
        {
            int ret;

            if (SPI_connect() != SPI_OK_CONNECT)
                elog(ERROR, "ambit: SPI_connect failed in resolve_parent_resource (meta)");

            ret = SPI_execute_with_args(
                "SELECT $1::regclass::text",
                1, (Oid[1]){REGCLASSOID}, (Datum[1]){ObjectIdGetDatum(parent_table)}, (char[1]){' '},
                true, 1);
            if (ret == SPI_OK_SELECT && SPI_processed == 1)
            {
                bool  isnull;
                char *s = TextDatumGetCString(SPI_getbinval(SPI_tuptable->vals[0], SPI_tuptable->tupdesc, 1, &isnull));
                strlcpy(parent_tbl_buf, s, sizeof(parent_tbl_buf));
                meta_found = true;
                pfree(s);
            }

            ret = SPI_execute_with_args(
                "SELECT resource_column FROM ambit.table_policies WHERE table_regclass = $1",
                1, (Oid[1]){REGCLASSOID}, (Datum[1]){ObjectIdGetDatum(parent_table)}, (char[1]){' '},
                true, 1);
            if (ret == SPI_OK_SELECT && SPI_processed == 1)
            {
                bool  isnull;
                char *s = TextDatumGetCString(SPI_getbinval(SPI_tuptable->vals[0], SPI_tuptable->tupdesc, 1, &isnull));
                strlcpy(parent_res_col, s, sizeof(parent_res_col));
                pfree(s);
            }
            else
            {
                Oid sys_nsp = get_namespace_oid("ambit_sys", true);
                if (OidIsValid(sys_nsp) && OidIsValid(get_relname_relid("indexed_tables", sys_nsp)))
                {
                    ret = SPI_execute_with_args(
                        "SELECT resource_column FROM ambit_sys.indexed_tables WHERE table_regclass = $1",
                        1, (Oid[1]){REGCLASSOID}, (Datum[1]){ObjectIdGetDatum(parent_table)}, (char[1]){' '},
                        true, 1);
                    if (ret == SPI_OK_SELECT && SPI_processed == 1)
                    {
                        bool  isnull;
                        char *s = TextDatumGetCString(SPI_getbinval(SPI_tuptable->vals[0], SPI_tuptable->tupdesc, 1, &isnull));
                        strlcpy(parent_res_col, s, sizeof(parent_res_col));
                        pfree(s);
                    }
                }
            }

            ret = SPI_execute_with_args(
                "SELECT a.attname::text "
                "FROM pg_catalog.pg_index i "
                "JOIN pg_catalog.pg_attribute a ON a.attrelid = i.indrelid AND a.attnum = i.indkey[0] "
                "WHERE i.indrelid = $1 AND i.indisprimary "
                "LIMIT 1",
                1, (Oid[1]){REGCLASSOID}, (Datum[1]){ObjectIdGetDatum(parent_table)}, (char[1]){' '},
                true, 1);
            if (ret == SPI_OK_SELECT && SPI_processed == 1)
            {
                bool  isnull;
                char *s = TextDatumGetCString(SPI_getbinval(SPI_tuptable->vals[0], SPI_tuptable->tupdesc, 1, &isnull));
                strlcpy(parent_pk_col, s, sizeof(parent_pk_col));
                pfree(s);
            }

            SPI_finish();
        }
        PG_FINALLY();
        {
            ambit_sys_exit(&sys_ctx);
        }
        PG_END_TRY();

        {
            AmbitPMetaCacheEntry *slot = &g_pmeta_cache[g_pmeta_next];
            g_pmeta_next = (g_pmeta_next + 1) % AMBIT_PMETA_CACHE_SLOTS;
            slot->valid = true;
            slot->xid = cur_xid;
            slot->cid = cur_cid;
            slot->parent_table = parent_table;
            slot->found = meta_found;
            strlcpy(slot->tbl_name, parent_tbl_buf, sizeof(slot->tbl_name));
            strlcpy(slot->res_col, parent_res_col, sizeof(slot->res_col));
            strlcpy(slot->pk_col, parent_pk_col, sizeof(slot->pk_col));
        }
    }

    if (!meta_found)
        return NULL;

    /* Now query parent_table (either as caller for RLS check, or as sys) */
    if (!check_rls)
        ambit_sys_enter(&sys_ctx);
    PG_TRY();
    {
        StringInfoData sql;
        int            ret;

        if (SPI_connect() != SPI_OK_CONNECT)
            elog(ERROR, "ambit: SPI_connect failed in resolve_parent_resource (data)");

        initStringInfo(&sql);
        appendStringInfo(&sql, "SELECT %s::text FROM %s WHERE %s = $1",
                         quote_identifier(parent_res_col),
                         parent_tbl_buf,
                         quote_identifier(parent_pk_col));

        ret = SPI_execute_with_args(sql.data, 1,
                                    (Oid[1]){parent_val_type},
                                    (Datum[1]){parent_val},
                                    (char[1]){' '},
                                    true, 1);
        if (ret == SPI_OK_SELECT && SPI_processed == 1)
        {
            bool  isnull;
            Datum d = SPI_getbinval(SPI_tuptable->vals[0], SPI_tuptable->tupdesc, 1, &isnull);
            if (!isnull)
            {
                char *s = TextDatumGetCString(d);
                result = MemoryContextStrdup(caller_cxt, s);
                pfree(s);
            }
        }
        pfree(sql.data);
        SPI_finish();
    }
    PG_FINALLY();
    {
        if (!check_rls)
            ambit_sys_exit(&sys_ctx);
    }
    PG_END_TRY();

    if (has_val_key)
    {
        AmbitPResCacheEntry *slot = &g_pres_cache[g_pres_next];
        g_pres_next = (g_pres_next + 1) % AMBIT_PRES_CACHE_SLOTS;
        slot->valid = true;
        slot->xid = cur_xid;
        slot->cid = cur_cid;
        slot->parent_table = parent_table;
        slot->role_oid = cur_role;
        slot->check_rls = check_rls;
        slot->val_type = parent_val_type;
        strlcpy(slot->val_key, val_key_buf, sizeof(slot->val_key));
        slot->found = (result != NULL);
        if (result != NULL)
            strlcpy(slot->res_id, result, sizeof(slot->res_id));
        else
            slot->res_id[0] = '\0';
    }

    return result;
}

static char *
ambit_generate_resource_id(const char *resource_type)
{
    unsigned char raw[16];
    size_t        tlen = strlen(resource_type);
    char         *res;

    if (!pg_strong_random(raw, sizeof(raw)))
        elog(ERROR, "ambit: pg_strong_random failed generating resource_id");

    /* RFC 4122 UUID version 4 */
    raw[6] = (raw[6] & 0x0f) | 0x40;
    raw[8] = (raw[8] & 0x3f) | 0x80;

    res = (char *) palloc(tlen + 38);
    snprintf(res, tlen + 38,
             "%s:%02x%02x%02x%02x-%02x%02x-%02x%02x-%02x%02x-%02x%02x%02x%02x%02x%02x",
             resource_type,
             raw[0], raw[1], raw[2], raw[3],
             raw[4], raw[5], raw[6], raw[7],
             raw[8], raw[9], raw[10], raw[11],
             raw[12], raw[13], raw[14], raw[15]);
    return res;
}

static bool
ambit_resource_exists(const char *res_id)
{
    AmbitSysCtx sys_ctx;
    bool        exists = false;

    if (res_id == NULL || res_id[0] == '\0')
        return false;

    ambit_sys_enter(&sys_ctx);
    PG_TRY();
    {
        int ret;
        if (SPI_connect() != SPI_OK_CONNECT)
            elog(ERROR, "ambit: SPI_connect failed in resource_exists");

        ret = SPI_execute_with_args(
            "SELECT 1 FROM ambit.resources WHERE id = $1",
            1, (Oid[1]){TEXTOID}, (Datum[1]){CStringGetTextDatum(res_id)}, (char[1]){' '},
            false, 1);
        if (ret == SPI_OK_SELECT && SPI_processed == 1)
            exists = true;

        SPI_finish();
    }
    PG_FINALLY();
    {
        ambit_sys_exit(&sys_ctx);
    }
    PG_END_TRY();

    return exists;
}

static char *
ambit_datum_to_cstring(Datum val, Oid typid)
{
    if (typid == TEXTOID || typid == VARCHAROID || typid == BPCHAROID)
        return TextDatumGetCString(val);
    {
        Oid  typoutput;
        bool typisvarlena;
        getTypeOutputInfo(typid, &typoutput, &typisvarlena);
        return OidOutputFunctionCall(typoutput, val);
    }
}

/*
 * Resolve the target parent resource_id for an INSERT on an owns_resource table:
 * - If pol.has_parent_column && pol.has_parent_table: FK lookup in parent_table (RLS-checked for non-admin).
 * - If pol.has_parent_column && !pol.has_parent_table: treat parent_column value directly as parent resource_id.
 * - If !pol.has_parent_column: default to 'root' if it exists (or NULL for admin if 'root' does not exist).
 */
static char *
ambit_resolve_insert_parent(Relation rel, TupleDesc tupdesc, HeapTuple tuple,
                            const AmbitTablePolicy *pol, bool is_admin)
{
    if (pol->has_parent_column)
    {
        int   p_attnum;
        bool  p_isnull;
        Datum p_datum;
        Oid   p_type;
        char *parent_res_id;

        p_attnum = SPI_fnumber(tupdesc, pol->parent_column);
        if (p_attnum <= 0)
            elog(ERROR, "ambit: parent column \"%s\" not found on table \"%s\"",
                 pol->parent_column, RelationGetRelationName(rel));

        p_datum = SPI_getbinval(tuple, tupdesc, p_attnum, &p_isnull);
        if (p_isnull)
            ereport(ERROR,
                    (errcode(ERRCODE_INSUFFICIENT_PRIVILEGE),
                     errmsg("ambit: parent column \"%s\" cannot be NULL on INSERT",
                            pol->parent_column)));

        p_type = TupleDescAttr(tupdesc, p_attnum - 1)->atttypid;
        if (pol->has_parent_table)
        {
            parent_res_id = ambit_resolve_parent_resource(pol->parent_table, p_datum, p_type, !is_admin);
            if (parent_res_id == NULL)
            {
                ereport(ERROR,
                        (errcode(ERRCODE_INSUFFICIENT_PRIVILEGE),
                         errmsg("ambit: parent record is not visible or does not exist for INSERT on \"%s\"",
                                RelationGetRelationName(rel))));
            }
        }
        else
        {
            parent_res_id = ambit_datum_to_cstring(p_datum, p_type);
            if (parent_res_id == NULL || parent_res_id[0] == '\0')
            {
                ereport(ERROR,
                        (errcode(ERRCODE_INSUFFICIENT_PRIVILEGE),
                         errmsg("ambit: parent column \"%s\" cannot be empty on INSERT",
                                pol->parent_column)));
            }
        }
        return parent_res_id;
    }

    if (ambit_resource_exists("root"))
        return pstrdup("root");

    if (!is_admin)
    {
        ereport(ERROR,
                (errcode(ERRCODE_INSUFFICIENT_PRIVILEGE),
                 errmsg("ambit: INSERT on \"%s\" has no parent_column and \"root\" resource does not exist",
                        RelationGetRelationName(rel))));
    }

    return NULL;
}

static void
ambit_grant_creator_role(const char *principal, const char *role_key, const char *resource_id)
{
    AmbitSysCtx sys_ctx;

    ambit_sys_enter(&sys_ctx);
    PG_TRY();
    {
        int ret;
        if (SPI_connect() != SPI_OK_CONNECT)
            elog(ERROR, "ambit: SPI_connect failed in creator_role grant");

        ret = SPI_execute_with_args(
            "INSERT INTO ambit.grants (subject_id, role_id, resource_id) "
            "VALUES ($1, $2, $3)",
            3,
            (Oid[3]){TEXTOID, TEXTOID, TEXTOID},
            (Datum[3]){
                CStringGetTextDatum(principal),
                CStringGetTextDatum(role_key),
                CStringGetTextDatum(resource_id)
            },
            (char[3]){' ', ' ', ' '},
            false, 0);
        if (ret != SPI_OK_INSERT)
            elog(ERROR, "ambit: failed to insert creator_role grant");

        SPI_finish();
    }
    PG_FINALLY();
    {
        ambit_sys_exit(&sys_ctx);
    }
    PG_END_TRY();

    /* Invalidate interval cache so INSERT ... RETURNING sees the new grant immediately */
    ambit_intervals_xact_reset();
}

/* ============================================================================
 * BEFORE INSERT Trigger
 * ============================================================================ */
static HeapTuple
ambit_stamp_tin_column(TupleDesc tupdesc, HeapTuple tuple, uint64 tin)
{
    int               tin_attnum = SPI_fnumber(tupdesc, "_ambit_tin");
    Form_pg_attribute att;
    Datum             val;
    bool              isnull = false;

    if (tin_attnum <= 0)
        return tuple;

    att = TupleDescAttr(tupdesc, tin_attnum - 1);
    if (att->attisdropped || att->atttypid != INT8OID)
        return tuple;

    val = Int64GetDatum((int64) tin);
    return heap_modify_tuple_by_cols(tuple, tupdesc, 1, &tin_attnum, &val, &isnull);
}

Datum
ambit_enforce_insert(PG_FUNCTION_ARGS)
{
    TriggerData     *trigdata = (TriggerData *) fcinfo->context;
    Relation         rel;
    TupleDesc        tupdesc;
    HeapTuple        newtuple;
    AmbitTablePolicy pol;
    char             principal[AMBIT_MAX_PRINCIPAL_LEN];
    char             scope[AMBIT_MAX_PRINCIPAL_LEN];
    bool             is_admin = false;
    bool             has_scope = false;
    int              res_attnum;
    bool             res_isnull;
    Datum            res_datum;

    if (!CALLED_AS_TRIGGER(fcinfo))
        elog(ERROR, "ambit_enforce_insert: not called by trigger manager");

    rel = trigdata->tg_relation;
    tupdesc = rel->rd_att;
    newtuple = trigdata->tg_newtuple ? trigdata->tg_newtuple : trigdata->tg_trigtuple;

    ambit_resolve_principal(principal, sizeof(principal), &is_admin,
                            scope, sizeof(scope), &has_scope, true);

    if (!is_admin)
    {
        AmbitRoleInfo rinfo;
        ambit_lookup_current_role(&rinfo);
        if (rinfo.read_only)
            ereport(ERROR,
                    (errcode(ERRCODE_INSUFFICIENT_PRIVILEGE),
                     errmsg("ambit: read-only principal login cannot INSERT")));
    }

    ambit_load_table_policy(rel->rd_id, &pol);
    if (!pol.found)
        return PointerGetDatum(newtuple);

    if (!is_admin && !pol.has_owner_column && !pol.has_insert_permission)
    {
        ereport(ERROR,
                (errcode(ERRCODE_INSUFFICIENT_PRIVILEGE),
                 errmsg("ambit: INSERT is not permitted on table \"%s\"",
                        RelationGetRelationName(rel))));
    }

    /* Enforce action_only columns on INSERT for non-admin callers */
    if (!is_admin)
    {
        AmbitColPolicy *col_pols = NULL;
        int             n_col_pols = 0;
        const char     *active_action = ambit_get_active_action();
        int             k;

        ambit_load_column_policies(rel->rd_id, &col_pols, &n_col_pols);

        for (k = 0; k < n_col_pols; k++)
        {
            AmbitColPolicy   *cp = &col_pols[k];
            int               attnum;
            Form_pg_attribute att;
            bool              val_null;
            Datum             val;

            if (strcmp(cp->mode, "action_only") != 0)
                continue;

            if (ambit_col_policy_matches_action(cp, active_action))
                continue;

            attnum = SPI_fnumber(tupdesc, cp->col_name);
            if (attnum <= 0)
                continue;

            att = TupleDescAttr(tupdesc, attnum - 1);
            if (att->attisdropped)
                continue;

            val = SPI_getbinval(newtuple, tupdesc, attnum, &val_null);
            if (val_null)
                continue;

            if (!att->atthasdef ||
                !ambit_value_matches_column_default(rel->rd_id, (AttrNumber) attnum,
                                                    att->atttypid, val))
            {
                ereport(ERROR,
                        (errcode(ERRCODE_INSUFFICIENT_PRIVILEGE),
                         errmsg("ambit: action_only column \"%s\" on \"%s\" cannot be set to a non-default value on INSERT outside an allowed action",
                                cp->col_name, RelationGetRelationName(rel))));
            }
        }

        if (col_pols)
            pfree(col_pols);
    }

    /* Built-in created_by_column: auto-stamp NULL/empty with current principal, reject spoofing */
    if (pol.has_created_by_column && !is_admin)
    {
        int               c_attnum = SPI_fnumber(tupdesc, pol.created_by_column);
        Form_pg_attribute c_att;
        bool              c_isnull;
        Datum             c_datum;
        bool              needs_stamp = false;

        if (c_attnum <= 0)
            elog(ERROR, "ambit: created_by column \"%s\" not found on table \"%s\"",
                 pol.created_by_column, RelationGetRelationName(rel));

        c_att = TupleDescAttr(tupdesc, c_attnum - 1);
        if (c_att->attisdropped)
            elog(ERROR, "ambit: created_by column \"%s\" is dropped on table \"%s\"",
                 pol.created_by_column, RelationGetRelationName(rel));

        c_datum = SPI_getbinval(newtuple, tupdesc, c_attnum, &c_isnull);
        if (c_isnull)
        {
            needs_stamp = true;
        }
        else
        {
            char *cb_val = ambit_datum_to_cstring(c_datum, c_att->atttypid);
            if (cb_val[0] == '\0')
            {
                needs_stamp = true;
            }
            else if (strcmp(cb_val, principal) != 0)
            {
                pfree(cb_val);
                ereport(ERROR,
                        (errcode(ERRCODE_INSUFFICIENT_PRIVILEGE),
                         errmsg("ambit: %s must match authenticated principal (%s)",
                                pol.created_by_column, principal)));
            }
            pfree(cb_val);
        }

        if (needs_stamp)
        {
            Datum stamp_val;
            bool  stamp_null = false;

            if (c_att->atttypid == TEXTOID)
            {
                stamp_val = CStringGetTextDatum(principal);
            }
            else
            {
                Oid typinput;
                Oid typioparam;
                getTypeInputInfo(c_att->atttypid, &typinput, &typioparam);
                stamp_val = OidInputFunctionCall(typinput, principal, typioparam, c_att->atttypmod);
            }

            newtuple = heap_modify_tuple_by_cols(newtuple, tupdesc, 1, &c_attnum,
                                                 &stamp_val, &stamp_null);
        }
    }

    /* User-self owner_column mode: caller may only insert rows owned by themselves */
    if (pol.has_owner_column)
    {
        if (!is_admin)
        {
            int   o_attnum = SPI_fnumber(tupdesc, pol.owner_column);
            bool  o_isnull;
            Datum o_datum;
            char *owner_val;

            if (o_attnum <= 0)
                elog(ERROR, "ambit: owner column \"%s\" not found on table \"%s\"",
                     pol.owner_column, RelationGetRelationName(rel));

            o_datum = SPI_getbinval(newtuple, tupdesc, o_attnum, &o_isnull);
            if (o_isnull)
                ereport(ERROR,
                        (errcode(ERRCODE_INSUFFICIENT_PRIVILEGE),
                         errmsg("ambit: owner column \"%s\" cannot be NULL on INSERT",
                                pol.owner_column)));

            owner_val = ambit_datum_to_cstring(o_datum, TupleDescAttr(tupdesc, o_attnum - 1)->atttypid);
            if (strcmp(owner_val, principal) != 0)
            {
                pfree(owner_val);
                ereport(ERROR,
                        (errcode(ERRCODE_INSUFFICIENT_PRIVILEGE),
                         errmsg("ambit: principal \"%s\" cannot INSERT row owned by another principal into \"%s\"",
                                principal, RelationGetRelationName(rel))));
            }
            pfree(owner_val);
        }
        return PointerGetDatum(newtuple);
    }

    res_attnum = SPI_fnumber(tupdesc, pol.resource_column);
    if (res_attnum <= 0)
        elog(ERROR, "ambit: resource column \"%s\" not found on table \"%s\"",
             pol.resource_column, RelationGetRelationName(rel));

    res_datum = SPI_getbinval(newtuple, tupdesc, res_attnum, &res_isnull);

    if (res_isnull)
    {
        char *parent_res_id;
        char *new_res_id;
        Datum mod_vals[1];

        if (!pol.owns_resource)
        {
            ereport(ERROR,
                    (errcode(ERRCODE_INSUFFICIENT_PRIVILEGE),
                     errmsg("ambit: INSERT on \"%s\" requires non-null \"%s\"",
                            RelationGetRelationName(rel), pol.resource_column)));
        }

        parent_res_id = ambit_resolve_insert_parent(rel, tupdesc, newtuple, &pol, is_admin);

        if (!is_admin &&
            !ambit_can_c(principal, false, has_scope ? scope : NULL,
                         pol.insert_permission, parent_res_id))
        {
            ereport(ERROR,
                    (errcode(ERRCODE_INSUFFICIENT_PRIVILEGE),
                     errmsg("ambit: principal \"%s\" lacks permission \"%s\" on parent resource \"%s\"",
                            principal, pol.insert_permission,
                            parent_res_id ? parent_res_id : "")));
        }

        new_res_id = ambit_generate_resource_id(pol.resource_type);
        ambit_create_resource_c(new_res_id, parent_res_id, pol.resource_type, "");

        {
            uint64 new_tin = 0;
            bool   has_tin = ambit_get_last_created_tin(new_res_id, &new_tin) ||
                             ambit_lookup_resource_tin(new_res_id, &new_tin);
            int    tin_attnum = SPI_fnumber(tupdesc, "_ambit_tin");

            if (!is_admin && pol.has_creator_role && pol.creator_role_key[0] != '\0')
                ambit_grant_creator_role(principal, pol.creator_role_key, new_res_id);

            if (has_tin && tin_attnum > 0 &&
                !TupleDescAttr(tupdesc, tin_attnum - 1)->attisdropped &&
                TupleDescAttr(tupdesc, tin_attnum - 1)->atttypid == INT8OID)
            {
                int   cols[2] = {res_attnum, tin_attnum};
                Datum vals[2] = {CStringGetTextDatum(new_res_id), Int64GetDatum((int64) new_tin)};
                bool  nulls[2] = {false, false};
                newtuple = heap_modify_tuple_by_cols(newtuple, tupdesc, 2, cols, vals, nulls);
            }
            else
            {
                mod_vals[0] = CStringGetTextDatum(new_res_id);
                newtuple = heap_modify_tuple_by_cols(newtuple, tupdesc, 1, &res_attnum,
                                                     mod_vals, (bool[1]){false});
            }
        }
        if (parent_res_id) pfree(parent_res_id);
        pfree(new_res_id);
        return PointerGetDatum(newtuple);
    }
    else
    {
        char         *res_id = TextDatumGetCString(res_datum);
        char         *actual_type = NULL;
        char         *parent_id = NULL;
        uint64        existing_tin = 0;
        bool          has_existing_tin = false;
        bool          exists = false;
        AmbitSysCtx   sys_ctx;
        MemoryContext caller_cxt = CurrentMemoryContext;

        ambit_sys_enter(&sys_ctx);
        PG_TRY();
        {
            int ret;
            if (SPI_connect() != SPI_OK_CONNECT)
                elog(ERROR, "ambit: SPI_connect failed in enforce_insert");

            ret = SPI_execute_with_args(
                "SELECT resource_type, parent_id, tin FROM ambit.resources WHERE id = $1",
                1, (Oid[1]){TEXTOID}, (Datum[1]){CStringGetTextDatum(res_id)}, (char[1]){' '},
                false, 1);
            if (ret == SPI_OK_SELECT && SPI_processed == 1)
            {
                bool  isnull;
                Datum d;
                exists = true;
                d = SPI_getbinval(SPI_tuptable->vals[0], SPI_tuptable->tupdesc, 1, &isnull);
                if (!isnull)
                {
                    char *s = TextDatumGetCString(d);
                    actual_type = MemoryContextStrdup(caller_cxt, s);
                    pfree(s);
                }
                d = SPI_getbinval(SPI_tuptable->vals[0], SPI_tuptable->tupdesc, 2, &isnull);
                if (!isnull)
                {
                    char *s = TextDatumGetCString(d);
                    parent_id = MemoryContextStrdup(caller_cxt, s);
                    pfree(s);
                }
                d = SPI_getbinval(SPI_tuptable->vals[0], SPI_tuptable->tupdesc, 3, &isnull);
                if (!isnull)
                {
                    existing_tin = (uint64) DatumGetInt64(d);
                    has_existing_tin = true;
                }
            }
            SPI_finish();
        }
        PG_FINALLY();
        {
            ambit_sys_exit(&sys_ctx);
        }
        PG_END_TRY();

        if (!exists)
        {
            char  *parent_res_id;
            uint64 new_tin = 0;

            if (!pol.owns_resource)
                ereport(ERROR,
                        (errcode(ERRCODE_FOREIGN_KEY_VIOLATION),
                         errmsg("ambit: resource \"%s\" does not exist", res_id)));

            if (res_id[0] == '\0' || strlen(res_id) >= AMBIT_MAX_PRINCIPAL_LEN)
                ereport(ERROR,
                        (errcode(ERRCODE_INVALID_PARAMETER_VALUE),
                         errmsg("ambit: invalid resource_id length")));

            parent_res_id = ambit_resolve_insert_parent(rel, tupdesc, newtuple, &pol, is_admin);

            if (!is_admin &&
                !ambit_can_c(principal, false, has_scope ? scope : NULL,
                             pol.insert_permission, parent_res_id))
            {
                ereport(ERROR,
                        (errcode(ERRCODE_INSUFFICIENT_PRIVILEGE),
                         errmsg("ambit: principal \"%s\" lacks permission \"%s\" on parent resource \"%s\"",
                                principal, pol.insert_permission,
                                parent_res_id ? parent_res_id : "")));
            }

            ambit_create_resource_c(res_id, parent_res_id, pol.resource_type, "");

            {
                bool has_tin = ambit_get_last_created_tin(res_id, &new_tin) ||
                               ambit_lookup_resource_tin(res_id, &new_tin);

                if (!is_admin && pol.has_creator_role && pol.creator_role_key[0] != '\0')
                    ambit_grant_creator_role(principal, pol.creator_role_key, res_id);

                if (has_tin)
                    newtuple = ambit_stamp_tin_column(tupdesc, newtuple, new_tin);
            }

            if (parent_res_id) pfree(parent_res_id);
            pfree(res_id);
            return PointerGetDatum(newtuple);
        }

        if (actual_type == NULL || strcmp(actual_type, pol.resource_type) != 0)
            ereport(ERROR,
                    (errcode(ERRCODE_CHECK_VIOLATION),
                     errmsg("ambit: resource \"%s\" has type \"%s\", expected \"%s\"",
                            res_id, actual_type ? actual_type : "", pol.resource_type)));

        /* Verify pol.parent_column matches the resource's actual parent_id if configured */
        if (pol.has_parent_column)
        {
            int p_attnum = SPI_fnumber(tupdesc, pol.parent_column);
            if (p_attnum > 0)
            {
                bool  p_isnull;
                Datum p_datum = SPI_getbinval(newtuple, tupdesc, p_attnum, &p_isnull);

                if (p_isnull)
                {
                    if (parent_id != NULL)
                        ereport(ERROR,
                                (errcode(ERRCODE_INSUFFICIENT_PRIVILEGE),
                                 errmsg("ambit: parent column \"%s\" does not match resource \"%s\" parent",
                                        pol.parent_column, res_id)));
                }
                else
                {
                    Oid   p_type = TupleDescAttr(tupdesc, p_attnum - 1)->atttypid;
                    char *expected_parent = pol.has_parent_table
                        ? ambit_resolve_parent_resource(pol.parent_table, p_datum, p_type, !is_admin)
                        : ambit_datum_to_cstring(p_datum, p_type);

                    if (expected_parent == NULL || parent_id == NULL ||
                        strcmp(expected_parent, parent_id) != 0)
                    {
                        if (expected_parent) pfree(expected_parent);
                        ereport(ERROR,
                                (errcode(ERRCODE_INSUFFICIENT_PRIVILEGE),
                                 errmsg("ambit: supplied resource \"%s\" parent does not match \"%s\"",
                                        res_id, pol.parent_column)));
                    }
                    pfree(expected_parent);
                }
            }
        }

        if (!is_admin && !(pol.owns_resource && ambit_active_action_created_resource(res_id)))
        {
            const char *check_res = (pol.owns_resource && parent_id != NULL) ? parent_id : res_id;
            if (!ambit_can_c(principal, false, has_scope ? scope : NULL,
                             pol.insert_permission, check_res))
            {
                ereport(ERROR,
                        (errcode(ERRCODE_INSUFFICIENT_PRIVILEGE),
                         errmsg("ambit: principal \"%s\" lacks permission \"%s\" on \"%s\"",
                                principal, pol.insert_permission, check_res)));
            }
        }

        if (has_existing_tin)
            newtuple = ambit_stamp_tin_column(tupdesc, newtuple, existing_tin);

        if (actual_type) pfree(actual_type);
        if (parent_id) pfree(parent_id);
        pfree(res_id);
    }

    return PointerGetDatum(newtuple);
}

/* ============================================================================
 * BEFORE UPDATE Trigger (Column Policy Matrix + Action-Only + Reparenting)
 * ============================================================================ */
static char *
ambit_lookup_action_permission(const char *action_key)
{
    AmbitSysCtx   sys_ctx;
    char         *perm = NULL;
    MemoryContext caller_cxt = CurrentMemoryContext;

    ambit_sys_enter(&sys_ctx);
    PG_TRY();
    {
        int ret;
        if (SPI_connect() != SPI_OK_CONNECT)
            elog(ERROR, "ambit: SPI_connect failed in lookup_action_permission");

        ret = SPI_execute_with_args(
            "SELECT required_permission FROM ambit.actions WHERE action_key = $1",
            1, (Oid[1]){TEXTOID}, (Datum[1]){CStringGetTextDatum(action_key)}, (char[1]){' '},
            true, 1);
        if (ret == SPI_OK_SELECT && SPI_processed == 1)
        {
            bool  isnull;
            Datum d = SPI_getbinval(SPI_tuptable->vals[0], SPI_tuptable->tupdesc, 1, &isnull);
            if (!isnull)
            {
                char *s = TextDatumGetCString(d);
                perm = MemoryContextStrdup(caller_cxt, s);
                pfree(s);
            }
        }
        SPI_finish();
    }
    PG_FINALLY();
    {
        ambit_sys_exit(&sys_ctx);
    }
    PG_END_TRY();

    return perm;
}

Datum
ambit_enforce_update(PG_FUNCTION_ARGS)
{
    TriggerData     *trigdata = (TriggerData *) fcinfo->context;
    Relation         rel;
    TupleDesc        tupdesc;
    HeapTuple        oldtuple;
    HeapTuple        newtuple;
    AmbitTablePolicy pol;
    char             principal[AMBIT_MAX_PRINCIPAL_LEN];
    char             scope[AMBIT_MAX_PRINCIPAL_LEN];
    bool             is_admin = false;
    bool             has_scope = false;
    int              res_attnum;
    bool             res_isnull;
    char            *res_id;
    AmbitColPolicy  *col_pols = NULL;
    int              n_col_pols = 0;
    int              attnum;

    if (!CALLED_AS_TRIGGER(fcinfo))
        elog(ERROR, "ambit_enforce_update: not called by trigger manager");

    oldtuple = trigdata->tg_trigtuple;
    newtuple = trigdata->tg_newtuple;

    /* Internal GiST key refresh bypasses user column policy checks */
    if (ambit_is_refreshing_keys())
        return PointerGetDatum(newtuple);

    rel = trigdata->tg_relation;
    tupdesc = rel->rd_att;

    ambit_resolve_principal(principal, sizeof(principal), &is_admin,
                            scope, sizeof(scope), &has_scope, true);

    if (!is_admin)
    {
        AmbitRoleInfo rinfo;
        ambit_lookup_current_role(&rinfo);
        if (rinfo.read_only)
            ereport(ERROR,
                    (errcode(ERRCODE_INSUFFICIENT_PRIVILEGE),
                     errmsg("ambit: read-only principal login cannot UPDATE")));
    }

    ambit_load_table_policy(rel->rd_id, &pol);
    if (!pol.found)
        return PointerGetDatum(newtuple);

    if (pol.has_owner_column)
    {
        int   o_attnum = SPI_fnumber(tupdesc, pol.owner_column);
        bool  o_isnull;
        Datum o_datum;

        if (o_attnum <= 0)
            elog(ERROR, "ambit: owner column \"%s\" not found", pol.owner_column);

        o_datum = SPI_getbinval(oldtuple, tupdesc, o_attnum, &o_isnull);
        if (!is_admin)
        {
            char *owner_val;
            if (o_isnull)
                ereport(ERROR,
                        (errcode(ERRCODE_INSUFFICIENT_PRIVILEGE),
                         errmsg("ambit: cannot UPDATE row with NULL owner column \"%s\"",
                                pol.owner_column)));
            owner_val = ambit_datum_to_cstring(o_datum, TupleDescAttr(tupdesc, o_attnum - 1)->atttypid);
            if (strcmp(owner_val, principal) != 0)
            {
                pfree(owner_val);
                ereport(ERROR,
                        (errcode(ERRCODE_INSUFFICIENT_PRIVILEGE),
                         errmsg("ambit: principal \"%s\" cannot UPDATE row owned by another principal",
                                principal)));
            }
            pfree(owner_val);
        }
        res_id = NULL;
    }
    else
    {
        res_attnum = SPI_fnumber(tupdesc, pol.resource_column);
        if (res_attnum <= 0)
            elog(ERROR, "ambit: resource column \"%s\" not found", pol.resource_column);

        {
            Datum rd = SPI_getbinval(oldtuple, tupdesc, res_attnum, &res_isnull);
            if (res_isnull)
                ereport(ERROR,
                        (errcode(ERRCODE_INSUFFICIENT_PRIVILEGE),
                         errmsg("ambit: cannot UPDATE row with NULL resource_id")));
            res_id = TextDatumGetCString(rd);
        }
    }

    /* Load column policies for this table */
    if (!is_admin)
        ambit_load_column_policies(rel->rd_id, &col_pols, &n_col_pols);

    /* Check every touched/changed user column (AND semantics across all columns) */
    if (!is_admin)
    {
        const char *active_action = ambit_get_active_action();

        for (attnum = 1; attnum <= tupdesc->natts; attnum++)
        {
            Form_pg_attribute att = TupleDescAttr(tupdesc, attnum - 1);
            const char       *col_name;
            bool              old_null, new_null;
            Datum             old_val, new_val;
            bool              in_set;
            bool              val_changed;
            AmbitColPolicy   *cp = NULL;
            int               k;

            if (att->attisdropped)
                continue;

            col_name = NameStr(att->attname);
            in_set = ambit_is_col_in_update_set(rel->rd_id, attnum);

            old_val = SPI_getbinval(oldtuple, tupdesc, attnum, &old_null);
            new_val = SPI_getbinval(newtuple, tupdesc, attnum, &new_null);

            if (old_null != new_null)
                val_changed = true;
            else if (old_null)
                val_changed = false;
            else
                val_changed = !datumIsEqual(old_val, new_val, att->attbyval, att->attlen);

            if (!in_set && !val_changed)
                continue;

            /* Block direct non-admin updates to internal GiST sort key & tin columns */
            if (strncmp(col_name, "_ambit_k_", 9) == 0 ||
                strncmp(col_name, "_ambit_ck_", 10) == 0 ||
                strcmp(col_name, "_ambit_tin") == 0)
            {
                ereport(ERROR,
                        (errcode(ERRCODE_INSUFFICIENT_PRIVILEGE),
                         errmsg("ambit: internal authorization column \"%s\" on \"%s\" cannot be modified directly",
                                col_name, RelationGetRelationName(rel))));
            }

            /* Always treat pol.owner_column (if set) or pol.resource_column as implicitly immutable */
            if (pol.has_owner_column)
            {
                if (strcmp(col_name, pol.owner_column) == 0)
                {
                    ereport(ERROR,
                            (errcode(ERRCODE_INSUFFICIENT_PRIVILEGE),
                             errmsg("ambit: owner column \"%s\" on \"%s\" is immutable",
                                    col_name, RelationGetRelationName(rel))));
                }
            }
            else if (strcmp(col_name, pol.resource_column) == 0)
            {
                ereport(ERROR,
                        (errcode(ERRCODE_INSUFFICIENT_PRIVILEGE),
                         errmsg("ambit: resource column \"%s\" on \"%s\" is immutable",
                                col_name, RelationGetRelationName(rel))));
            }

            /* Always treat pol.created_by_column (if set) as implicitly immutable */
            if (pol.has_created_by_column && strcmp(col_name, pol.created_by_column) == 0)
            {
                ereport(ERROR,
                        (errcode(ERRCODE_INSUFFICIENT_PRIVILEGE),
                         errmsg("ambit: created_by column \"%s\" on \"%s\" is immutable",
                                col_name, RelationGetRelationName(rel))));
            }

            /* Find column policy */
            for (k = 0; k < n_col_pols; k++)
            {
                if (strcmp(col_pols[k].col_name, col_name) == 0)
                {
                    cp = &col_pols[k];
                    break;
                }
            }

            if (cp != NULL)
            {
                if (strcmp(cp->mode, "immutable") == 0)
                {
                    ereport(ERROR,
                            (errcode(ERRCODE_INSUFFICIENT_PRIVILEGE),
                             errmsg("ambit: column \"%s\" on \"%s\" is immutable",
                                    col_name, RelationGetRelationName(rel))));
                }
                else if (strcmp(cp->mode, "action_only") == 0)
                {
                    const char *req_perm = NULL;
                    char       *act_perm = NULL;

                    if (!ambit_col_policy_matches_action(cp, active_action))
                    {
                        ereport(ERROR,
                                (errcode(ERRCODE_INSUFFICIENT_PRIVILEGE),
                                 errmsg("ambit: column \"%s\" can only be modified via ambit.run('%s', ...)",
                                        col_name,
                                        cp->n_action_keys > 0 ? cp->action_keys[0] : "")));
                    }

                    if (cp->has_update_perm)
                    {
                        req_perm = cp->update_perm;
                    }
                    else
                    {
                        act_perm = ambit_lookup_action_permission(active_action);
                        req_perm = act_perm;
                    }

                    if (!pol.has_owner_column)
                    {
                        if (req_perm == NULL ||
                            !ambit_can_c(principal, false, has_scope ? scope : NULL, req_perm, res_id))
                        {
                            ereport(ERROR,
                                    (errcode(ERRCODE_INSUFFICIENT_PRIVILEGE),
                                     errmsg("ambit: principal \"%s\" lacks permission \"%s\" for action \"%s\" on column \"%s\"",
                                            principal, req_perm ? req_perm : "", active_action, col_name)));
                        }
                    }

                    if (act_perm)
                        pfree(act_perm);
                }
                else /* mode == 'permission' */
                {
                    if (!cp->has_update_perm)
                    {
                        ereport(ERROR,
                                (errcode(ERRCODE_INSUFFICIENT_PRIVILEGE),
                                 errmsg("ambit: column \"%s\" has no update_permission configured",
                                        col_name)));
                    }

                    if (!ambit_can_c(principal, false, has_scope ? scope : NULL,
                                     cp->update_perm, res_id))
                    {
                        ereport(ERROR,
                                (errcode(ERRCODE_INSUFFICIENT_PRIVILEGE),
                                 errmsg("ambit: principal \"%s\" lacks permission \"%s\" to update column \"%s\"",
                                        principal, cp->update_perm, col_name)));
                    }
                }
            }
            else if (!pol.has_owner_column)
            {
                if (!pol.has_update_default_permission)
                {
                    ereport(ERROR,
                            (errcode(ERRCODE_INSUFFICIENT_PRIVILEGE),
                             errmsg("ambit: column \"%s\" on \"%s\" is not updatable",
                                    col_name, RelationGetRelationName(rel))));
                }

                if (!ambit_can_c(principal, false, has_scope ? scope : NULL,
                                 pol.update_default_permission, res_id))
                {
                    ereport(ERROR,
                            (errcode(ERRCODE_INSUFFICIENT_PRIVILEGE),
                             errmsg("ambit: principal \"%s\" lacks default update permission \"%s\" on column \"%s\"",
                                    principal, pol.update_default_permission, col_name)));
                }
            }
        }
    }

    /* Handle reparenting when parent_column changes */
    if (!pol.has_owner_column && pol.owns_resource && pol.has_parent_column)
    {
        int               p_attnum = SPI_fnumber(tupdesc, pol.parent_column);
        bool              old_p_null, new_p_null;
        Datum             old_p_val, new_p_val;
        Form_pg_attribute patt;
        bool              parent_changed;

        if (p_attnum > 0)
        {
            patt = TupleDescAttr(tupdesc, p_attnum - 1);
            old_p_val = SPI_getbinval(oldtuple, tupdesc, p_attnum, &old_p_null);
            new_p_val = SPI_getbinval(newtuple, tupdesc, p_attnum, &new_p_null);

            if (old_p_null != new_p_null)
                parent_changed = true;
            else if (old_p_null)
                parent_changed = false;
            else
                parent_changed = !datumIsEqual(old_p_val, new_p_val, patt->attbyval, patt->attlen);

            if (parent_changed)
            {
                char       *old_parent_res;
                char       *new_parent_res;
                AmbitSysCtx sys_ctx;

                if (new_p_null)
                    ereport(ERROR,
                            (errcode(ERRCODE_INSUFFICIENT_PRIVILEGE),
                             errmsg("ambit: cannot reparent row to NULL parent")));

                if (!is_admin && !pol.has_insert_permission)
                    ereport(ERROR,
                            (errcode(ERRCODE_INSUFFICIENT_PRIVILEGE),
                             errmsg("ambit: reparenting requires insert_permission on \"%s\"",
                                    RelationGetRelationName(rel))));

                if (pol.has_parent_table)
                {
                    old_parent_res = old_p_null ? NULL :
                        ambit_resolve_parent_resource(pol.parent_table, old_p_val, patt->atttypid, false);
                    new_parent_res = ambit_resolve_parent_resource(pol.parent_table, new_p_val, patt->atttypid, !is_admin);
                }
                else
                {
                    old_parent_res = old_p_null ? NULL : ambit_datum_to_cstring(old_p_val, patt->atttypid);
                    new_parent_res = ambit_datum_to_cstring(new_p_val, patt->atttypid);
                    if (new_parent_res != NULL && new_parent_res[0] == '\0')
                    {
                        pfree(new_parent_res);
                        new_parent_res = NULL;
                    }
                }

                if (new_parent_res == NULL)
                    ereport(ERROR,
                            (errcode(ERRCODE_INSUFFICIENT_PRIVILEGE),
                             errmsg("ambit: target parent is not visible or does not exist")));

                if (!is_admin)
                {
                    if (old_parent_res == NULL ||
                        !ambit_can_c(principal, false, has_scope ? scope : NULL,
                                     pol.insert_permission, old_parent_res))
                    {
                        ereport(ERROR,
                                (errcode(ERRCODE_INSUFFICIENT_PRIVILEGE),
                                 errmsg("ambit: principal \"%s\" lacks permission \"%s\" on old parent",
                                        principal, pol.insert_permission)));
                    }

                    if (!ambit_can_c(principal, false, has_scope ? scope : NULL,
                                     pol.insert_permission, new_parent_res))
                    {
                        ereport(ERROR,
                                (errcode(ERRCODE_INSUFFICIENT_PRIVILEGE),
                                 errmsg("ambit: principal \"%s\" lacks permission \"%s\" on target parent \"%s\"",
                                        principal, pol.insert_permission, new_parent_res)));
                    }
                }

                /* Update ambit.resources.parent_id (fires resource move trigger!) */
                {
                    uint64 moved_tin = 0;
                    bool   has_moved_tin = false;

                    ambit_sys_enter(&sys_ctx);
                    ambit_set_reparenting_res_id(res_id);
                    PG_TRY();
                    {
                        int ret;
                        if (SPI_connect() != SPI_OK_CONNECT)
                            elog(ERROR, "ambit: SPI_connect failed in reparent");

                        ret = SPI_execute_with_args(
                            "UPDATE ambit.resources SET parent_id = $1 WHERE id = $2",
                            2,
                            (Oid[2]){TEXTOID, TEXTOID},
                            (Datum[2]){CStringGetTextDatum(new_parent_res), CStringGetTextDatum(res_id)},
                            (char[2]){' ', ' '},
                            false, 0);
                        if (ret != SPI_OK_UPDATE)
                            elog(ERROR, "ambit: failed to update parent_id during reparent");

                        /* Read post-trigger tin updated by ambit_resources_maintain_tree */
                        ret = SPI_execute_with_args(
                            "SELECT tin FROM ambit.resources WHERE id = $1",
                            1,
                            (Oid[1]){TEXTOID},
                            (Datum[1]){CStringGetTextDatum(res_id)},
                            (char[1]){' '},
                            false, 1);
                        if (ret == SPI_OK_SELECT && SPI_processed == 1)
                        {
                            bool  t_isnull;
                            Datum td = SPI_getbinval(SPI_tuptable->vals[0], SPI_tuptable->tupdesc, 1, &t_isnull);
                            if (!t_isnull)
                            {
                                moved_tin = (uint64) DatumGetInt64(td);
                                has_moved_tin = true;
                            }
                        }

                        SPI_finish();
                    }
                    PG_FINALLY();
                    {
                        ambit_set_reparenting_res_id(NULL);
                        ambit_sys_exit(&sys_ctx);
                    }
                    PG_END_TRY();

                    if (has_moved_tin)
                        newtuple = ambit_stamp_tin_column(tupdesc, newtuple, moved_tin);
                }

                if (old_parent_res) pfree(old_parent_res);
                pfree(new_parent_res);
            }
        }
    }

    /* Keep _ambit_tin synced if an admin directly re-pointed resource_column */
    if (is_admin && !pol.has_owner_column)
    {
        bool  new_res_null;
        Datum new_res_datum = SPI_getbinval(newtuple, tupdesc, res_attnum, &new_res_null);
        if (!new_res_null)
        {
            char *new_res_id = TextDatumGetCString(new_res_datum);
            if (res_id == NULL || strcmp(new_res_id, res_id) != 0)
            {
                uint64 updated_tin = 0;
                if (ambit_lookup_resource_tin(new_res_id, &updated_tin))
                    newtuple = ambit_stamp_tin_column(tupdesc, newtuple, updated_tin);
            }
            pfree(new_res_id);
        }
    }

    if (col_pols)
        pfree(col_pols);
    if (res_id)
        pfree(res_id);
    return PointerGetDatum(newtuple);
}

/* ============================================================================
 * BEFORE DELETE Trigger
 * ============================================================================ */
Datum
ambit_enforce_delete(PG_FUNCTION_ARGS)
{
    TriggerData     *trigdata = (TriggerData *) fcinfo->context;
    Relation         rel;
    TupleDesc        tupdesc;
    HeapTuple        oldtuple;
    AmbitTablePolicy pol;
    char             principal[AMBIT_MAX_PRINCIPAL_LEN];
    char             scope[AMBIT_MAX_PRINCIPAL_LEN];
    bool             is_admin = false;
    bool             has_scope = false;
    int              res_attnum;
    bool             res_isnull;
    Datum            res_datum;
    char            *res_id;

    if (!CALLED_AS_TRIGGER(fcinfo))
        elog(ERROR, "ambit_enforce_delete: not called by trigger manager");

    rel = trigdata->tg_relation;
    tupdesc = rel->rd_att;
    oldtuple = trigdata->tg_trigtuple;

    ambit_resolve_principal(principal, sizeof(principal), &is_admin,
                            scope, sizeof(scope), &has_scope, true);

    if (is_admin)
        return PointerGetDatum(oldtuple);

    {
        AmbitRoleInfo rinfo;
        ambit_lookup_current_role(&rinfo);
        if (rinfo.read_only)
            ereport(ERROR,
                    (errcode(ERRCODE_INSUFFICIENT_PRIVILEGE),
                     errmsg("ambit: read-only principal login cannot DELETE")));
    }

    ambit_load_table_policy(rel->rd_id, &pol);
    if (!pol.found)
        return PointerGetDatum(oldtuple);

    if (pol.has_owner_column)
    {
        int   o_attnum = SPI_fnumber(tupdesc, pol.owner_column);
        bool  o_isnull;
        Datum o_datum;
        char *owner_val;

        if (o_attnum <= 0)
            elog(ERROR, "ambit: owner column \"%s\" not found", pol.owner_column);

        o_datum = SPI_getbinval(oldtuple, tupdesc, o_attnum, &o_isnull);
        if (o_isnull)
            ereport(ERROR,
                    (errcode(ERRCODE_INSUFFICIENT_PRIVILEGE),
                     errmsg("ambit: cannot DELETE row with NULL owner column \"%s\"",
                            pol.owner_column)));

        owner_val = ambit_datum_to_cstring(o_datum, TupleDescAttr(tupdesc, o_attnum - 1)->atttypid);
        if (strcmp(owner_val, principal) != 0)
        {
            pfree(owner_val);
            ereport(ERROR,
                    (errcode(ERRCODE_INSUFFICIENT_PRIVILEGE),
                     errmsg("ambit: principal \"%s\" cannot DELETE row owned by another principal from \"%s\"",
                            principal, RelationGetRelationName(rel))));
        }
        pfree(owner_val);
        return PointerGetDatum(oldtuple);
    }

    if (!pol.has_delete_permission)
    {
        ereport(ERROR,
                (errcode(ERRCODE_INSUFFICIENT_PRIVILEGE),
                 errmsg("ambit: DELETE is not permitted on table \"%s\"",
                        RelationGetRelationName(rel))));
    }

    res_attnum = SPI_fnumber(tupdesc, pol.resource_column);
    if (res_attnum <= 0)
        elog(ERROR, "ambit: resource column \"%s\" not found", pol.resource_column);

    res_datum = SPI_getbinval(oldtuple, tupdesc, res_attnum, &res_isnull);
    if (res_isnull)
        ereport(ERROR,
                (errcode(ERRCODE_INSUFFICIENT_PRIVILEGE),
                 errmsg("ambit: cannot DELETE row with NULL resource_id")));

    res_id = TextDatumGetCString(res_datum);
    if (!ambit_can_c(principal, false, has_scope ? scope : NULL,
                     pol.delete_permission, res_id))
    {
        ereport(ERROR,
                (errcode(ERRCODE_INSUFFICIENT_PRIVILEGE),
                 errmsg("ambit: principal \"%s\" lacks permission \"%s\" to DELETE from \"%s\"",
                        principal, pol.delete_permission, RelationGetRelationName(rel))));
    }

    pfree(res_id);
    return PointerGetDatum(oldtuple);
}

/* ============================================================================
 * AFTER DELETE Trigger: Atomic Owned Resource Cleanup (Leaf-to-Root via tin DESC)
 *
 * Because PostgreSQL's RI_FKey_cascade_del appends child AFTER DELETE triggers
 * to the tail of the current statement's AfterTriggers queue (after the parent's
 * AFTER DELETE trigger), we queue owned resource_ids in TopTransactionContext
 * during AFTER DELETE and flush them in ExecutorEnd sorted by Euler `tin DESC`
 * (mathematically guaranteed child-before-parent for arbitrary cascade depth).
 * ============================================================================ */
static char **g_pending_del_ids = NULL;
static int    g_pending_del_count = 0;
static int    g_pending_del_cap = 0;

void
ambit_queue_resource_delete(const char *res_id)
{
    MemoryContext oldcxt;

    if (res_id == NULL || res_id[0] == '\0' || TopTransactionContext == NULL)
        return;

    oldcxt = MemoryContextSwitchTo(TopTransactionContext);
    if (g_pending_del_count >= g_pending_del_cap)
    {
        int new_cap = (g_pending_del_cap == 0) ? 16 : (g_pending_del_cap * 2);
        if (g_pending_del_ids == NULL)
            g_pending_del_ids = (char **) palloc(sizeof(char *) * new_cap);
        else
            g_pending_del_ids = (char **) repalloc(g_pending_del_ids, sizeof(char *) * new_cap);
        g_pending_del_cap = new_cap;
    }
    g_pending_del_ids[g_pending_del_count++] = pstrdup(res_id);
    MemoryContextSwitchTo(oldcxt);
}

int
ambit_get_pending_delete_count(void)
{
    return g_pending_del_count;
}

void
ambit_truncate_pending_deletes(int count)
{
    if (count <= 0)
    {
        g_pending_del_ids = NULL;
        g_pending_del_count = 0;
        g_pending_del_cap = 0;
    }
    else if (count < g_pending_del_count)
    {
        g_pending_del_count = count;
    }
}

void
ambit_flush_pending_resource_deletes(int base_count)
{
    int           n;
    int           i;
    Datum        *d_ids;
    ArrayType    *arr_ids;
    AmbitSysCtx   sys_ctx;
    bool          deleted_any = false;

    if (base_count < 0)
        base_count = 0;
    if (g_pending_del_count <= base_count)
        return;

    n = g_pending_del_count - base_count;
    d_ids = (Datum *) palloc(sizeof(Datum) * n);
    for (i = 0; i < n; i++)
        d_ids[i] = CStringGetTextDatum(g_pending_del_ids[base_count + i]);

    /* Pop BEFORE SPI so error paths or nested executors never re-process these IDs */
    g_pending_del_count = base_count;

    arr_ids = construct_array(d_ids, n, TEXTOID, -1, false, TYPALIGN_INT);

    ambit_sys_enter(&sys_ctx);
    PG_TRY();
    {
        int    ret;
        uint64 n_ordered = 0;
        char **ordered_ids = NULL;

        if (SPI_connect() != SPI_OK_CONNECT)
            elog(ERROR, "ambit: SPI_connect failed in flush_pending_resource_deletes");

        /* Sort leaf-to-root via Euler tin DESC so children ALWAYS delete before parents */
        ret = SPI_execute_with_args(
            "SELECT id FROM ambit.resources WHERE id = ANY($1::text[]) ORDER BY tin DESC",
            1, (Oid[1]){TEXTARRAYOID}, (Datum[1]){PointerGetDatum(arr_ids)}, (char[1]){' '},
            false, 0);
        if (ret != SPI_OK_SELECT)
            elog(ERROR, "ambit: failed to order pending resource deletes");

        n_ordered = SPI_processed;
        if (n_ordered > 0)
        {
            uint64 k;
            ordered_ids = (char **) palloc(sizeof(char *) * n_ordered);
            for (k = 0; k < n_ordered; k++)
            {
                bool isnull;
                ordered_ids[k] = TextDatumGetCString(
                    SPI_getbinval(SPI_tuptable->vals[k], SPI_tuptable->tupdesc, 1, &isnull));
            }

            for (k = 0; k < n_ordered; k++)
            {
                ret = SPI_execute_with_args(
                    "DELETE FROM ambit.resources WHERE id = $1",
                    1, (Oid[1]){TEXTOID}, (Datum[1]){CStringGetTextDatum(ordered_ids[k])}, (char[1]){' '},
                    false, 0);
                if (ret != SPI_OK_DELETE)
                    elog(ERROR, "ambit: failed to delete owned resource \"%s\"", ordered_ids[k]);
                if (SPI_processed > 0)
                    deleted_any = true;
            }
        }

        if (deleted_any)
            SPI_execute("UPDATE ambit_sys.state SET tree_version = tree_version + 1", false, 0);

        SPI_finish();
    }
    PG_FINALLY();
    {
        ambit_sys_exit(&sys_ctx);
    }
    PG_END_TRY();

    if (deleted_any)
        ambit_intervals_xact_reset();

    pfree(d_ids);
    pfree(arr_ids);
}

Datum
ambit_enforce_delete_after(PG_FUNCTION_ARGS)
{
    TriggerData     *trigdata = (TriggerData *) fcinfo->context;
    Relation         rel;
    TupleDesc        tupdesc;
    HeapTuple        oldtuple;
    AmbitTablePolicy pol;
    int              res_attnum;
    bool             res_isnull;
    Datum            res_datum;
    char            *res_id;

    if (!CALLED_AS_TRIGGER(fcinfo))
        elog(ERROR, "ambit_enforce_delete_after: not called by trigger manager");

    rel = trigdata->tg_relation;
    tupdesc = rel->rd_att;
    oldtuple = trigdata->tg_trigtuple;

    ambit_load_table_policy(rel->rd_id, &pol);
    if (!pol.found || !pol.owns_resource || pol.has_owner_column)
        return PointerGetDatum(oldtuple);

    res_attnum = SPI_fnumber(tupdesc, pol.resource_column);
    if (res_attnum <= 0)
        return PointerGetDatum(oldtuple);

    res_datum = SPI_getbinval(oldtuple, tupdesc, res_attnum, &res_isnull);
    if (res_isnull)
        return PointerGetDatum(oldtuple);

    res_id = TextDatumGetCString(res_datum);
    ambit_queue_resource_delete(res_id);
    pfree(res_id);
    return PointerGetDatum(oldtuple);
}

/* ============================================================================
 * Track 1 Indexed Table Maintenance Triggers (ambit.index_table without RLS)
 * ============================================================================ */
typedef struct AmbitIndexedTableMeta
{
    bool found;
    char resource_column[NAMEDATALEN];
    bool has_resource_type;
    char resource_type[AMBIT_MAX_PRINCIPAL_LEN];
    bool owns_resource;
    bool has_parent_column;
    char parent_column[NAMEDATALEN];
    bool has_parent_table;
    Oid  parent_table;
    bool has_creator_role;
    char creator_role[AMBIT_MAX_PRINCIPAL_LEN];
} AmbitIndexedTableMeta;

static void
ambit_load_indexed_table_meta(Oid relid, AmbitIndexedTableMeta *meta)
{
    AmbitSysCtx sys_ctx;

    memset(meta, 0, sizeof(*meta));

    ambit_sys_enter(&sys_ctx);
    PG_TRY();
    {
        Oid sys_nsp = get_namespace_oid("ambit_sys", true);
        if (OidIsValid(sys_nsp) && OidIsValid(get_relname_relid("indexed_tables", sys_nsp)))
        {
            int ret;
            if (SPI_connect() != SPI_OK_CONNECT)
                elog(ERROR, "ambit: SPI_connect failed in load_indexed_table_meta");

            ret = SPI_execute_with_args(
                "SELECT resource_column, resource_type, owns_resource, "
                "       parent_column, parent_table, creator_role "
                "FROM ambit_sys.indexed_tables WHERE table_regclass = $1",
                1, (Oid[1]){REGCLASSOID}, (Datum[1]){ObjectIdGetDatum(relid)}, (char[1]){' '},
                true, 1);

            if (ret == SPI_OK_SELECT && SPI_processed == 1)
            {
                HeapTuple tup = SPI_tuptable->vals[0];
                TupleDesc td = SPI_tuptable->tupdesc;
                bool      isnull;
                Datum     d;
                char     *s;

                meta->found = true;

                d = SPI_getbinval(tup, td, 1, &isnull);
                if (!isnull) { s = TextDatumGetCString(d); strlcpy(meta->resource_column, s, sizeof(meta->resource_column)); pfree(s); }

                d = SPI_getbinval(tup, td, 2, &isnull);
                if (!isnull) { s = TextDatumGetCString(d); strlcpy(meta->resource_type, s, sizeof(meta->resource_type)); meta->has_resource_type = (meta->resource_type[0] != '\0'); pfree(s); }

                d = SPI_getbinval(tup, td, 3, &isnull);
                meta->owns_resource = (!isnull && DatumGetBool(d));

                d = SPI_getbinval(tup, td, 4, &isnull);
                if (!isnull) { s = TextDatumGetCString(d); strlcpy(meta->parent_column, s, sizeof(meta->parent_column)); meta->has_parent_column = (meta->parent_column[0] != '\0'); pfree(s); }

                d = SPI_getbinval(tup, td, 5, &isnull);
                if (!isnull) { meta->parent_table = DatumGetObjectId(d); meta->has_parent_table = OidIsValid(meta->parent_table); }

                d = SPI_getbinval(tup, td, 6, &isnull);
                if (!isnull) { s = TextDatumGetCString(d); strlcpy(meta->creator_role, s, sizeof(meta->creator_role)); meta->has_creator_role = (meta->creator_role[0] != '\0'); pfree(s); }
            }
            SPI_finish();
        }
    }
    PG_FINALLY();
    {
        ambit_sys_exit(&sys_ctx);
    }
    PG_END_TRY();
}

Datum
ambit_maint_indexed_table(PG_FUNCTION_ARGS)
{
    TriggerData          *trigdata = (TriggerData *) fcinfo->context;
    Relation              rel;
    TupleDesc             tupdesc;
    HeapTuple             newtuple;
    AmbitTablePolicy      tpol;
    AmbitIndexedTableMeta meta;
    int                   res_attnum;
    bool                  res_isnull;
    Datum                 res_datum;

    if (!CALLED_AS_TRIGGER(fcinfo))
        elog(ERROR, "ambit_maint_indexed_table: not called by trigger manager");

    if (ambit_is_refreshing_keys())
        return PointerGetDatum(TRIGGER_FIRED_BY_UPDATE(trigdata->tg_event)
                                   ? trigdata->tg_newtuple
                                   : trigdata->tg_trigtuple);

    rel = trigdata->tg_relation;
    tupdesc = rel->rd_att;
    newtuple = TRIGGER_FIRED_BY_UPDATE(trigdata->tg_event)
                   ? trigdata->tg_newtuple
                   : trigdata->tg_trigtuple;

    /* If table is also protected by ambit.protect_table, ambit_enforce_* already maintains _ambit_tin */
    ambit_load_table_policy(rel->rd_id, &tpol);
    if (tpol.found)
        return PointerGetDatum(newtuple);

    ambit_load_indexed_table_meta(rel->rd_id, &meta);
    if (!meta.found)
        return PointerGetDatum(newtuple);

    res_attnum = SPI_fnumber(tupdesc, meta.resource_column);
    if (res_attnum <= 0)
        return PointerGetDatum(newtuple);

    if (TRIGGER_FIRED_BY_INSERT(trigdata->tg_event))
    {
        res_datum = SPI_getbinval(newtuple, tupdesc, res_attnum, &res_isnull);

        if (res_isnull)
        {
            if (meta.owns_resource && meta.has_resource_type)
            {
                AmbitTablePolicy synth_pol;
                char            *parent_res_id;
                char            *new_res_id;
                uint64           new_tin = 0;
                bool             has_tin;
                int              tin_attnum = SPI_fnumber(tupdesc, "_ambit_tin");

                memset(&synth_pol, 0, sizeof(synth_pol));
                strlcpy(synth_pol.resource_column, meta.resource_column, sizeof(synth_pol.resource_column));
                strlcpy(synth_pol.resource_type, meta.resource_type, sizeof(synth_pol.resource_type));
                synth_pol.owns_resource = true;
                synth_pol.has_parent_column = meta.has_parent_column;
                strlcpy(synth_pol.parent_column, meta.parent_column, sizeof(synth_pol.parent_column));
                synth_pol.has_parent_table = meta.has_parent_table;
                synth_pol.parent_table = meta.parent_table;

                parent_res_id = ambit_resolve_insert_parent(rel, tupdesc, newtuple, &synth_pol, true);
                new_res_id = ambit_generate_resource_id(meta.resource_type);
                ambit_create_resource_c(new_res_id, parent_res_id, meta.resource_type, "");

                has_tin = ambit_get_last_created_tin(new_res_id, &new_tin) ||
                          ambit_lookup_resource_tin(new_res_id, &new_tin);

                if (has_tin && tin_attnum > 0 &&
                    !TupleDescAttr(tupdesc, tin_attnum - 1)->attisdropped &&
                    TupleDescAttr(tupdesc, tin_attnum - 1)->atttypid == INT8OID)
                {
                    int   cols[2] = {res_attnum, tin_attnum};
                    Datum vals[2] = {CStringGetTextDatum(new_res_id), Int64GetDatum((int64) new_tin)};
                    bool  nulls[2] = {false, false};
                    newtuple = heap_modify_tuple_by_cols(newtuple, tupdesc, 2, cols, vals, nulls);
                }
                else
                {
                    Datum mod_val = CStringGetTextDatum(new_res_id);
                    bool  mod_null = false;
                    newtuple = heap_modify_tuple_by_cols(newtuple, tupdesc, 1, &res_attnum, &mod_val, &mod_null);
                }

                if (parent_res_id) pfree(parent_res_id);
                pfree(new_res_id);
            }
        }
        else
        {
            char  *res_id = TextDatumGetCString(res_datum);
            uint64 res_tin = 0;

            if (!ambit_lookup_resource_tin(res_id, &res_tin) &&
                meta.owns_resource && meta.has_resource_type && res_id[0] != '\0')
            {
                AmbitTablePolicy synth_pol;
                char            *parent_res_id;

                memset(&synth_pol, 0, sizeof(synth_pol));
                strlcpy(synth_pol.resource_column, meta.resource_column, sizeof(synth_pol.resource_column));
                strlcpy(synth_pol.resource_type, meta.resource_type, sizeof(synth_pol.resource_type));
                synth_pol.owns_resource = true;
                synth_pol.has_parent_column = meta.has_parent_column;
                strlcpy(synth_pol.parent_column, meta.parent_column, sizeof(synth_pol.parent_column));
                synth_pol.has_parent_table = meta.has_parent_table;
                synth_pol.parent_table = meta.parent_table;

                parent_res_id = ambit_resolve_insert_parent(rel, tupdesc, newtuple, &synth_pol, true);
                ambit_create_resource_c(res_id, parent_res_id, meta.resource_type, "");
                if (parent_res_id) pfree(parent_res_id);

                if (ambit_get_last_created_tin(res_id, &res_tin) ||
                    ambit_lookup_resource_tin(res_id, &res_tin))
                    newtuple = ambit_stamp_tin_column(tupdesc, newtuple, res_tin);
            }
            else if (res_tin > 0)
            {
                newtuple = ambit_stamp_tin_column(tupdesc, newtuple, res_tin);
            }
            pfree(res_id);
        }
    }
    else if (TRIGGER_FIRED_BY_UPDATE(trigdata->tg_event))
    {
        HeapTuple oldtuple = trigdata->tg_trigtuple;
        bool      old_null, new_null;
        Datum     old_d = SPI_getbinval(oldtuple, tupdesc, res_attnum, &old_null);
        Datum     new_d = SPI_getbinval(newtuple, tupdesc, res_attnum, &new_null);
        bool      res_changed = false;

        if (old_null != new_null)
            res_changed = true;
        else if (!old_null)
        {
            char *os = TextDatumGetCString(old_d);
            char *ns = TextDatumGetCString(new_d);
            res_changed = (strcmp(os, ns) != 0);
            pfree(os);
            pfree(ns);
        }

        if (res_changed)
        {
            if (new_null)
            {
                int tin_attnum = SPI_fnumber(tupdesc, "_ambit_tin");
                if (tin_attnum > 0 && !TupleDescAttr(tupdesc, tin_attnum - 1)->attisdropped)
                {
                    Datum nv = (Datum) 0;
                    bool  nn = true;
                    newtuple = heap_modify_tuple_by_cols(newtuple, tupdesc, 1, &tin_attnum, &nv, &nn);
                }
            }
            else
            {
                char  *res_id = TextDatumGetCString(new_d);
                uint64 res_tin = 0;
                if (ambit_lookup_resource_tin(res_id, &res_tin))
                    newtuple = ambit_stamp_tin_column(tupdesc, newtuple, res_tin);
                pfree(res_id);
            }
        }
    }

    return PointerGetDatum(newtuple);
}

Datum
ambit_maint_indexed_delete_after(PG_FUNCTION_ARGS)
{
    TriggerData          *trigdata = (TriggerData *) fcinfo->context;
    Relation              rel;
    TupleDesc             tupdesc;
    HeapTuple             oldtuple;
    AmbitTablePolicy      tpol;
    AmbitIndexedTableMeta meta;
    int                   res_attnum;
    bool                  res_isnull;
    Datum                 res_datum;
    char                 *res_id;

    if (!CALLED_AS_TRIGGER(fcinfo))
        elog(ERROR, "ambit_maint_indexed_delete_after: not called by trigger manager");

    rel = trigdata->tg_relation;
    tupdesc = rel->rd_att;
    oldtuple = trigdata->tg_trigtuple;

    ambit_load_table_policy(rel->rd_id, &tpol);
    if (tpol.found)
        return PointerGetDatum(oldtuple);

    ambit_load_indexed_table_meta(rel->rd_id, &meta);
    if (!meta.found || !meta.owns_resource)
        return PointerGetDatum(oldtuple);

    res_attnum = SPI_fnumber(tupdesc, meta.resource_column);
    if (res_attnum <= 0)
        return PointerGetDatum(oldtuple);

    res_datum = SPI_getbinval(oldtuple, tupdesc, res_attnum, &res_isnull);
    if (res_isnull)
        return PointerGetDatum(oldtuple);

    res_id = TextDatumGetCString(res_datum);
    ambit_queue_resource_delete(res_id);
    pfree(res_id);
    return PointerGetDatum(oldtuple);
}

/* ============================================================================
 * Named Action Runner: ambit.run(action_key text, payload jsonb) RETURNS jsonb
 * ============================================================================ */
Datum
ambit_run(PG_FUNCTION_ARGS)
{
    char          *action_key;
    Datum          payload_datum;
    char           principal[AMBIT_MAX_PRINCIPAL_LEN];
    char           scope[AMBIT_MAX_PRINCIPAL_LEN];
    bool           is_admin = false;
    bool           has_scope = false;
    char          *req_perm = NULL;
    char          *handler_sql = NULL;
    char          *payload_res_id = NULL;
    char         **allowed_roles = NULL;
    int            n_allowed_roles = 0;
    bool           allow_catalog_ops = false;
    const char    *active_res_for_frame;
    AmbitSysCtx    sys_ctx;
    Datum          result_datum = (Datum) 0;
    bool           has_result = false;
    MemoryContext  caller_cxt = CurrentMemoryContext;
    int            i;

    if (PG_ARGISNULL(0))
        ereport(ERROR,
                (errcode(ERRCODE_INVALID_PARAMETER_VALUE),
                 errmsg("ambit.run(): action_key cannot be NULL")));

    action_key = text_to_cstring(PG_GETARG_TEXT_PP(0));
    if (PG_ARGISNULL(1))
        payload_datum = DirectFunctionCall1(jsonb_in, CStringGetDatum("{}"));
    else
        payload_datum = PG_GETARG_DATUM(1);

    ambit_resolve_principal(principal, sizeof(principal), &is_admin,
                            scope, sizeof(scope), &has_scope, true);

    if (!is_admin)
    {
        AmbitRoleInfo rinfo;
        ambit_lookup_current_role(&rinfo);
        if (rinfo.read_only)
            ereport(ERROR,
                    (errcode(ERRCODE_INSUFFICIENT_PRIVILEGE),
                     errmsg("ambit: read-only principal login cannot execute ambit.run()")));
    }

    /* Look up action definition & payload->>'resource_id' via sys */
    ambit_sys_enter(&sys_ctx);
    PG_TRY();
    {
        int ret;
        if (SPI_connect() != SPI_OK_CONNECT)
            elog(ERROR, "ambit: SPI_connect failed in ambit_run (lookup)");

        ret = SPI_execute_with_args(
            "SELECT required_permission, handler_sql, allowed_grant_roles, allow_catalog_ops "
            "FROM ambit.actions WHERE action_key = $1",
            1, (Oid[1]){TEXTOID}, (Datum[1]){CStringGetTextDatum(action_key)}, (char[1]){' '},
            true, 1);

        if (ret != SPI_OK_SELECT || SPI_processed != 1)
            ereport(ERROR,
                    (errcode(ERRCODE_UNDEFINED_OBJECT),
                     errmsg("ambit: unknown action \"%s\"", action_key)));

        {
            HeapTuple tup = SPI_tuptable->vals[0];
            TupleDesc td = SPI_tuptable->tupdesc;
            bool      isnull;
            Datum     d;
            char     *s;

            d = SPI_getbinval(tup, td, 1, &isnull);
            if (!isnull)
            {
                s = TextDatumGetCString(d);
                req_perm = MemoryContextStrdup(caller_cxt, s);
                pfree(s);
            }
            else
            {
                req_perm = MemoryContextStrdup(caller_cxt, "");
            }

            d = SPI_getbinval(tup, td, 2, &isnull);
            s = TextDatumGetCString(d);
            handler_sql = MemoryContextStrdup(caller_cxt, s);
            pfree(s);

            d = SPI_getbinval(tup, td, 3, &isnull);
            if (!isnull)
            {
                ArrayType *arr = DatumGetArrayTypeP(d);
                Datum     *elems = NULL;
                bool      *nulls = NULL;
                int        nelems = 0;
                int        j;

                deconstruct_array(arr, TEXTOID, -1, false, TYPALIGN_INT,
                                  &elems, &nulls, &nelems);
                if (nelems > 0)
                {
                    allowed_roles = (char **) MemoryContextAllocZero(
                        caller_cxt, sizeof(char *) * nelems);
                    for (j = 0; j < nelems; j++)
                    {
                        if (!nulls[j])
                        {
                            char *rs = TextDatumGetCString(elems[j]);
                            allowed_roles[n_allowed_roles++] = MemoryContextStrdup(caller_cxt, rs);
                            pfree(rs);
                        }
                    }
                }
                if (elems) pfree(elems);
                if (nulls) pfree(nulls);
            }

            d = SPI_getbinval(tup, td, 4, &isnull);
            allow_catalog_ops = (!isnull && DatumGetBool(d));
        }

        ret = SPI_execute_with_args(
            "SELECT $1->>'resource_id'",
            1, (Oid[1]){JSONBOID}, (Datum[1]){payload_datum}, (char[1]){' '},
            true, 1);
        if (ret == SPI_OK_SELECT && SPI_processed == 1)
        {
            bool  isnull;
            Datum d = SPI_getbinval(SPI_tuptable->vals[0], SPI_tuptable->tupdesc, 1, &isnull);
            if (!isnull)
            {
                char *s = TextDatumGetCString(d);
                payload_res_id = MemoryContextStrdup(caller_cxt, s);
                pfree(s);
            }
        }

        SPI_finish();
    }
    PG_FINALLY();
    {
        ambit_sys_exit(&sys_ctx);
    }
    PG_END_TRY();

    /* ALWAYS enforce required_permission when non-empty for non-admin callers */
    if (!is_admin && req_perm != NULL && req_perm[0] != '\0')
    {
        if (payload_res_id == NULL || payload_res_id[0] == '\0')
        {
            ereport(ERROR,
                    (errcode(ERRCODE_INSUFFICIENT_PRIVILEGE),
                     errmsg("ambit.run(\"%s\"): payload must include non-empty \"resource_id\" for required permission \"%s\"",
                            action_key, req_perm)));
        }

        if (!ambit_can_c(principal, false, has_scope ? scope : NULL, req_perm, payload_res_id))
        {
            ereport(ERROR,
                    (errcode(ERRCODE_INSUFFICIENT_PRIVILEGE),
                     errmsg("ambit: principal \"%s\" lacks permission \"%s\" for action \"%s\" on \"%s\"",
                            principal, req_perm, action_key, payload_res_id)));
        }
    }

    /*
     * Security invariant: when required_permission == '' (onboarding / root creation),
     * we did NOT verify permission on payload->>'resource_id', so we MUST NOT bind
     * payload_res_id as the authorized active action resource (otherwise an attacker
     * could pass an arbitrary victim resource_id!). Such actions may only operate on
     * resources freshly created inside the same action via action_create_resource().
     */
    if (req_perm != NULL && req_perm[0] != '\0')
        active_res_for_frame = payload_res_id ? payload_res_id : "";
    else
        active_res_for_frame = "";

    /* Execute handler_sql as the ACTUAL caller (full RLS + BEFORE triggers active!) */
    ambit_push_action(action_key,
                      active_res_for_frame,
                      req_perm ? req_perm : "",
                      allow_catalog_ops,
                      allowed_roles,
                      n_allowed_roles);
    PG_TRY();
    {
        int    ret;
        uint64 rows;

        if (SPI_connect() != SPI_OK_CONNECT)
            elog(ERROR, "ambit: SPI_connect failed in ambit_run (exec)");

        ret = SPI_execute_with_args(handler_sql, 1,
                                    (Oid[1]){JSONBOID},
                                    (Datum[1]){payload_datum},
                                    (char[1]){' '},
                                    false, 0);
        if (ret < 0)
            elog(ERROR, "ambit: action \"%s\" handler failed (code %d)", action_key, ret);

        rows = SPI_processed;

        if (SPI_tuptable != NULL && SPI_processed > 0 && SPI_tuptable->tupdesc->natts >= 1)
        {
            Oid   coltype = TupleDescAttr(SPI_tuptable->tupdesc, 0)->atttypid;
            bool  isnull;
            Datum d = SPI_getbinval(SPI_tuptable->vals[0], SPI_tuptable->tupdesc, 1, &isnull);

            if (!isnull && coltype == JSONBOID)
            {
                MemoryContext oldcxt = MemoryContextSwitchTo(caller_cxt);
                result_datum = datumCopy(d, false, -1);
                MemoryContextSwitchTo(oldcxt);
                has_result = true;
            }
        }

        if (!has_result)
        {
            char          json_buf[128];
            MemoryContext oldcxt;
            snprintf(json_buf, sizeof(json_buf), "{\"ok\": true, \"rows\": %llu}",
                     (unsigned long long) rows);
            oldcxt = MemoryContextSwitchTo(caller_cxt);
            result_datum = DirectFunctionCall1(jsonb_in, CStringGetDatum(json_buf));
            MemoryContextSwitchTo(oldcxt);
            has_result = true;
        }

        SPI_finish();
    }
    PG_FINALLY();
    {
        ambit_pop_action();
    }
    PG_END_TRY();

    pfree(action_key);
    pfree(req_perm);
    pfree(handler_sql);
    if (payload_res_id) pfree(payload_res_id);
    if (allowed_roles)
    {
        for (i = 0; i < n_allowed_roles; i++)
            pfree(allowed_roles[i]);
        pfree(allowed_roles);
    }

    PG_RETURN_DATUM(result_datum);
}

/* ============================================================================
 * Action-Scoped Atomic Primitives:
 *   ambit.action_grant(resource_id, target_principal, role_key, expires_at DEFAULT NULL)
 *   ambit.action_revoke(resource_id, target_principal, role_key DEFAULT NULL)
 *   ambit.action_list_grants(resource_id)
 *   ambit.action_create_resource(resource_id, resource_type, parent_id, display_name DEFAULT NULL)
 *   ambit.action_move_resource(resource_id, new_parent_id)
 *   ambit.action_set_resource_active(resource_id, is_active)
 *   ambit.action_upsert_principal(principal_id, kind, display_name DEFAULT NULL)
 *   ambit.action_add_group_member(group_id, member_id)
 *   ambit.action_remove_group_member(group_id, member_id)
 *   ambit.action_upsert_role(role_key, permission_keys)
 *   ambit.action_delete_role(role_key)
 * ============================================================================ */
static bool
ambit_resource_in_subtree(const char *child_id, const char *ancestor_id)
{
    AmbitSysCtx sys_ctx;
    bool        inside = false;

    if (child_id == NULL || child_id[0] == '\0' ||
        ancestor_id == NULL || ancestor_id[0] == '\0')
        return false;

    if (strcmp(child_id, ancestor_id) == 0)
        return true;

    ambit_sys_enter(&sys_ctx);
    PG_TRY();
    {
        int ret;
        if (SPI_connect() != SPI_OK_CONNECT)
            elog(ERROR, "ambit: SPI_connect failed in resource_in_subtree");

        ret = SPI_execute_with_args(
            "SELECT (c.tin >= a.tin AND c.tout <= a.tout) "
            "FROM ambit.resources c, ambit.resources a "
            "WHERE c.id = $1 AND a.id = $2",
            2,
            (Oid[2]){TEXTOID, TEXTOID},
            (Datum[2]){CStringGetTextDatum(child_id), CStringGetTextDatum(ancestor_id)},
            (char[2]){' ', ' '},
            false, 1);

        if (ret == SPI_OK_SELECT && SPI_processed == 1)
        {
            bool  isnull;
            Datum d = SPI_getbinval(SPI_tuptable->vals[0], SPI_tuptable->tupdesc, 1, &isnull);
            if (!isnull && DatumGetBool(d))
                inside = true;
        }
        SPI_finish();
    }
    PG_FINALLY();
    {
        ambit_sys_exit(&sys_ctx);
    }
    PG_END_TRY();

    return inside;
}

static void
ambit_require_active_action_resource(const char *func_name, const char *resource_id)
{
    const char *active_action = ambit_get_active_action();
    const char *active_res = ambit_get_active_action_resource();
    bool        matches_active = false;

    if (active_action == NULL)
    {
        ereport(ERROR,
                (errcode(ERRCODE_INSUFFICIENT_PRIVILEGE),
                 errmsg("ambit: %s() may only be called inside ambit.run()", func_name)));
    }

    if (resource_id != NULL && resource_id[0] != '\0')
    {
        if (active_res != NULL && active_res[0] != '\0' &&
            (strcmp(resource_id, active_res) == 0 ||
             ambit_resource_in_subtree(resource_id, active_res)))
            matches_active = true;
        else if (ambit_active_action_created_resource(resource_id))
            matches_active = true;
    }

    if (!matches_active)
    {
        ereport(ERROR,
                (errcode(ERRCODE_INSUFFICIENT_PRIVILEGE),
                 errmsg("ambit: %s() resource_id \"%s\" does not match authorized action resource \"%s\"",
                        func_name,
                        resource_id ? resource_id : "",
                        active_res ? active_res : "")));
    }
}

static void
ambit_require_catalog_action(const char *func_name)
{
    const char *active_action = ambit_get_active_action();

    if (active_action == NULL)
    {
        ereport(ERROR,
                (errcode(ERRCODE_INSUFFICIENT_PRIVILEGE),
                 errmsg("ambit: %s() may only be called inside ambit.run()", func_name)));
    }

    if (!ambit_active_action_allows_catalog_ops())
    {
        ereport(ERROR,
                (errcode(ERRCODE_INSUFFICIENT_PRIVILEGE),
                 errmsg("ambit: %s() is not permitted by action \"%s\" (allow_catalog_ops is false)",
                        func_name, active_action)));
    }
}

Datum
ambit_action_grant(PG_FUNCTION_ARGS)
{
    char         *resource_id;
    char         *target_principal;
    char         *role_key;
    bool          has_expires = false;
    TimestampTz   expires_at = 0;
    bool          has_valid_from = false;
    TimestampTz   valid_from = 0;
    char         *require_same_ancestor_type = NULL;
    AmbitSysCtx   sys_ctx;
    Datum         result_datum = (Datum) 0;
    MemoryContext caller_cxt = CurrentMemoryContext;

    if (PG_ARGISNULL(0) || PG_ARGISNULL(1) || PG_ARGISNULL(2))
        ereport(ERROR,
                (errcode(ERRCODE_INVALID_PARAMETER_VALUE),
                 errmsg("ambit.action_grant(): resource_id, target_principal, and role_key cannot be NULL")));

    resource_id = text_to_cstring(PG_GETARG_TEXT_PP(0));
    target_principal = text_to_cstring(PG_GETARG_TEXT_PP(1));
    role_key = text_to_cstring(PG_GETARG_TEXT_PP(2));
    if (PG_NARGS() >= 4 && !PG_ARGISNULL(3))
    {
        expires_at = PG_GETARG_TIMESTAMPTZ(3);
        has_expires = true;
    }
    if (PG_NARGS() >= 5 && !PG_ARGISNULL(4))
    {
        valid_from = PG_GETARG_TIMESTAMPTZ(4);
        has_valid_from = true;
    }
    if (PG_NARGS() >= 6 && !PG_ARGISNULL(5))
    {
        require_same_ancestor_type = text_to_cstring(PG_GETARG_TEXT_PP(5));
        if (require_same_ancestor_type[0] == '\0')
        {
            pfree(require_same_ancestor_type);
            require_same_ancestor_type = NULL;
        }
    }

    if (!(ambit_active_action_allows_catalog_ops() &&
          ambit_active_action_explicitly_allows_grant_role(role_key)))
    {
        ambit_require_active_action_resource("ambit.action_grant", resource_id);
    }

    if (!ambit_active_action_allows_grant_role(role_key))
    {
        ereport(ERROR,
                (errcode(ERRCODE_INSUFFICIENT_PRIVILEGE),
                 errmsg("ambit.action_grant(): role \"%s\" is not permitted by action \"%s\"",
                        role_key, ambit_get_active_action())));
    }

    ambit_sys_enter(&sys_ctx);
    PG_TRY();
    {
        int   ret;
        Oid   gtypes[5] = {TEXTOID, TEXTOID, TEXTOID, TIMESTAMPTZOID, TIMESTAMPTZOID};
        Datum gvals[5];
        char  gnulls[5] = {' ', ' ', ' ', 'n', 'n'};
        char *existing_id = NULL;

        if (SPI_connect() != SPI_OK_CONNECT)
            elog(ERROR, "ambit: SPI_connect failed in action_grant");

        /* Verify target_principal exists in ambit.principals (read_only=false to see same-statement CTE writes) */
        ret = SPI_execute_with_args(
            "SELECT 1 FROM ambit.principals WHERE id = $1",
            1, (Oid[1]){TEXTOID}, (Datum[1]){CStringGetTextDatum(target_principal)}, (char[1]){' '},
            false, 1);
        if (ret != SPI_OK_SELECT || SPI_processed != 1)
            ereport(ERROR,
                    (errcode(ERRCODE_FOREIGN_KEY_VIOLATION),
                     errmsg("ambit.action_grant(): target principal \"%s\" does not exist",
                            target_principal)));

        /* Verify role_key exists in ambit.roles */
        ret = SPI_execute_with_args(
            "SELECT 1 FROM ambit.roles WHERE id = $1",
            1, (Oid[1]){TEXTOID}, (Datum[1]){CStringGetTextDatum(role_key)}, (char[1]){' '},
            false, 1);
        if (ret != SPI_OK_SELECT || SPI_processed != 1)
            ereport(ERROR,
                    (errcode(ERRCODE_FOREIGN_KEY_VIOLATION),
                     errmsg("ambit.action_grant(): role \"%s\" does not exist", role_key)));

        /* Optional cross-tenant sharing guard: target_principal must hold an active grant on nearest ancestor of given type */
        if (require_same_ancestor_type != NULL)
        {
            char anc_id[AMBIT_MAX_PRINCIPAL_LEN];
            bool anc_found = false;

            ret = SPI_execute_with_args(
                "SELECT anc.id "
                "FROM ambit.resources r "
                "JOIN ambit.resources anc "
                "  ON anc.tin <= r.tin "
                " AND anc.tout >= r.tout "
                " AND anc.is_active "
                " AND anc.resource_type = $2 "
                "WHERE r.id = $1 "
                "ORDER BY (anc.tout - anc.tin) ASC "
                "LIMIT 1",
                2,
                (Oid[2]){TEXTOID, TEXTOID},
                (Datum[2]){CStringGetTextDatum(resource_id), CStringGetTextDatum(require_same_ancestor_type)},
                (char[2]){' ', ' '},
                false, 1);

            if (ret == SPI_OK_SELECT && SPI_processed == 1)
            {
                bool  isnull;
                Datum d = SPI_getbinval(SPI_tuptable->vals[0], SPI_tuptable->tupdesc, 1, &isnull);
                if (!isnull)
                {
                    char *s = TextDatumGetCString(d);
                    strlcpy(anc_id, s, sizeof(anc_id));
                    pfree(s);
                    anc_found = true;
                }
            }

            if (!anc_found)
            {
                ereport(ERROR,
                        (errcode(ERRCODE_INSUFFICIENT_PRIVILEGE),
                         errmsg("ambit: resource %s has no active ancestor of type %s",
                                resource_id, require_same_ancestor_type)));
            }

            /* Check direct or transitive active group membership with at least one active, non-expired grant on anc.id */
            {
                Oid  ambit_nsp = get_namespace_oid("ambit", true);
                Oid  princ_relid = OidIsValid(ambit_nsp) ? get_relname_relid("principals", ambit_nsp) : InvalidOid;
                bool has_expires_col = (OidIsValid(princ_relid) && get_attnum(princ_relid, "expires_at") != InvalidAttrNumber);

                ret = SPI_execute_with_args(
                    has_expires_col ?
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
                    "SELECT 1 "
                    "FROM ambit.grants g "
                    "JOIN eff_subjects es ON es.id = g.subject_id "
                    "WHERE g.resource_id = $2 "
                    "  AND (g.valid_from IS NULL OR g.valid_from <= pg_catalog.now()) "
                    "  AND (g.valid_until IS NULL OR g.valid_until > pg_catalog.now()) "
                    "LIMIT 1"
                    :
                    "WITH RECURSIVE eff_subjects(id) AS ("
                    "  SELECT p.id FROM ambit.principals p WHERE p.id = $1 AND p.is_active "
                    "  UNION "
                    "  SELECT gm.group_id "
                    "  FROM ambit.group_members gm "
                    "  JOIN eff_subjects es ON es.id = gm.member_id "
                    "  JOIN ambit.principals gp ON gp.id = gm.group_id AND gp.is_active"
                    ") "
                    "SELECT 1 "
                    "FROM ambit.grants g "
                    "JOIN eff_subjects es ON es.id = g.subject_id "
                    "WHERE g.resource_id = $2 "
                    "  AND (g.valid_from IS NULL OR g.valid_from <= pg_catalog.now()) "
                    "  AND (g.valid_until IS NULL OR g.valid_until > pg_catalog.now()) "
                    "LIMIT 1",
                    2,
                    (Oid[2]){TEXTOID, TEXTOID},
                    (Datum[2]){CStringGetTextDatum(target_principal), CStringGetTextDatum(anc_id)},
                    (char[2]){' ', ' '},
                    false, 1);
            }

            if (ret != SPI_OK_SELECT || SPI_processed != 1)
            {
                ereport(ERROR,
                        (errcode(ERRCODE_INSUFFICIENT_PRIVILEGE),
                         errmsg("ambit: target principal %s does not belong to %s %s",
                                target_principal, require_same_ancestor_type, anc_id)));
            }
        }

        gvals[0] = CStringGetTextDatum(target_principal);
        gvals[1] = CStringGetTextDatum(role_key);
        gvals[2] = CStringGetTextDatum(resource_id);
        if (has_expires)
        {
            gvals[3] = TimestampTzGetDatum(expires_at);
            gnulls[3] = ' ';
        }
        else
        {
            gvals[3] = (Datum) 0;
            gnulls[3] = 'n';
        }
        if (has_valid_from)
        {
            gvals[4] = TimestampTzGetDatum(valid_from);
            gnulls[4] = ' ';
        }
        else
        {
            gvals[4] = (Datum) 0;
            gnulls[4] = 'n';
        }

        /* Idempotent upsert on (subject_id, role_id, resource_id) */
        ret = SPI_execute_with_args(
            "SELECT id FROM ambit.grants "
            "WHERE subject_id = $1 AND role_id = $2 AND resource_id = $3 "
            "LIMIT 1",
            3, gtypes, gvals, gnulls, false, 1);
        if (ret == SPI_OK_SELECT && SPI_processed == 1)
        {
            bool isnull;
            existing_id = TextDatumGetCString(
                SPI_getbinval(SPI_tuptable->vals[0], SPI_tuptable->tupdesc, 1, &isnull));
        }

        if (existing_id != NULL)
        {
            Oid   utypes[3] = {TIMESTAMPTZOID, TIMESTAMPTZOID, TEXTOID};
            Datum uvals[3] = {gvals[4], gvals[3], CStringGetTextDatum(existing_id)};
            char  unulls[3] = {gnulls[4], gnulls[3], ' '};

            ret = SPI_execute_with_args(
                "UPDATE ambit.grants "
                "SET valid_from = $1, valid_until = $2 "
                "WHERE id = $3 "
                "RETURNING pg_catalog.jsonb_build_object("
                "  'ok', true, 'grant_id', id, 'subject_id', subject_id, "
                "  'role_id', role_id, 'resource_id', resource_id, "
                "  'valid_from', valid_from, 'valid_until', valid_until)",
                3, utypes, uvals, unulls, false, 1);
            if (ret != SPI_OK_UPDATE_RETURNING || SPI_processed != 1)
                elog(ERROR, "ambit.action_grant(): failed to update existing grant");
            pfree(existing_id);
        }
        else
        {
            ret = SPI_execute_with_args(
                "INSERT INTO ambit.grants (subject_id, role_id, resource_id, valid_until, valid_from) "
                "VALUES ($1, $2, $3, $4, $5) "
                "RETURNING pg_catalog.jsonb_build_object("
                "  'ok', true, 'grant_id', id, 'subject_id', subject_id, "
                "  'role_id', role_id, 'resource_id', resource_id, "
                "  'valid_from', valid_from, 'valid_until', valid_until)",
                5, gtypes, gvals, gnulls, false, 1);
            if (ret != SPI_OK_INSERT_RETURNING || SPI_processed != 1)
                elog(ERROR, "ambit.action_grant(): failed to insert grant");
        }

        {
            bool          isnull;
            Datum         d = SPI_getbinval(SPI_tuptable->vals[0], SPI_tuptable->tupdesc, 1, &isnull);
            MemoryContext oldcxt = MemoryContextSwitchTo(caller_cxt);
            result_datum = datumCopy(d, false, -1);
            MemoryContextSwitchTo(oldcxt);
        }

        SPI_finish();
    }
    PG_FINALLY();
    {
        ambit_sys_exit(&sys_ctx);
    }
    PG_END_TRY();

    ambit_intervals_xact_reset();

    pfree(resource_id);
    pfree(target_principal);
    pfree(role_key);
    if (require_same_ancestor_type) pfree(require_same_ancestor_type);

    PG_RETURN_DATUM(result_datum);
}

Datum
ambit_action_revoke(PG_FUNCTION_ARGS)
{
    char         *resource_id;
    char         *target_principal;
    char         *role_key = NULL;
    AmbitSysCtx   sys_ctx;
    uint64        revoked = 0;
    char          json_buf[128];
    Datum         result_datum;

    if (PG_ARGISNULL(0) || PG_ARGISNULL(1))
        ereport(ERROR,
                (errcode(ERRCODE_INVALID_PARAMETER_VALUE),
                 errmsg("ambit.action_revoke(): resource_id and target_principal cannot be NULL")));

    resource_id = text_to_cstring(PG_GETARG_TEXT_PP(0));
    target_principal = text_to_cstring(PG_GETARG_TEXT_PP(1));
    if (!PG_ARGISNULL(2))
        role_key = text_to_cstring(PG_GETARG_TEXT_PP(2));

    ambit_require_active_action_resource("ambit.action_revoke", resource_id);

    ambit_sys_enter(&sys_ctx);
    PG_TRY();
    {
        int ret;

        if (SPI_connect() != SPI_OK_CONNECT)
            elog(ERROR, "ambit: SPI_connect failed in action_revoke");

        if (role_key != NULL && role_key[0] != '\0')
        {
            ret = SPI_execute_with_args(
                "DELETE FROM ambit.grants "
                "WHERE resource_id = $1 AND subject_id = $2 AND role_id = $3",
                3,
                (Oid[3]){TEXTOID, TEXTOID, TEXTOID},
                (Datum[3]){
                    CStringGetTextDatum(resource_id),
                    CStringGetTextDatum(target_principal),
                    CStringGetTextDatum(role_key)
                },
                (char[3]){' ', ' ', ' '},
                false, 0);
        }
        else
        {
            ret = SPI_execute_with_args(
                "DELETE FROM ambit.grants "
                "WHERE resource_id = $1 AND subject_id = $2",
                2,
                (Oid[2]){TEXTOID, TEXTOID},
                (Datum[2]){
                    CStringGetTextDatum(resource_id),
                    CStringGetTextDatum(target_principal)
                },
                (char[2]){' ', ' '},
                false, 0);
        }

        if (ret != SPI_OK_DELETE)
            elog(ERROR, "ambit.action_revoke(): failed to delete grant");

        revoked = SPI_processed;
        SPI_finish();
    }
    PG_FINALLY();
    {
        ambit_sys_exit(&sys_ctx);
    }
    PG_END_TRY();

    ambit_intervals_xact_reset();

    pfree(resource_id);
    pfree(target_principal);
    if (role_key) pfree(role_key);

    snprintf(json_buf, sizeof(json_buf), "{\"ok\": true, \"revoked\": %llu}",
             (unsigned long long) revoked);
    result_datum = DirectFunctionCall1(jsonb_in, CStringGetDatum(json_buf));
    PG_RETURN_DATUM(result_datum);
}

Datum
ambit_action_list_grants(PG_FUNCTION_ARGS)
{
    char         *resource_id;
    AmbitSysCtx   sys_ctx;
    Datum         result_datum = (Datum) 0;
    MemoryContext caller_cxt = CurrentMemoryContext;

    if (PG_ARGISNULL(0))
        ereport(ERROR,
                (errcode(ERRCODE_INVALID_PARAMETER_VALUE),
                 errmsg("ambit.action_list_grants(): resource_id cannot be NULL")));

    resource_id = text_to_cstring(PG_GETARG_TEXT_PP(0));

    ambit_require_active_action_resource("ambit.action_list_grants", resource_id);

    ambit_sys_enter(&sys_ctx);
    PG_TRY();
    {
        int ret;

        if (SPI_connect() != SPI_OK_CONNECT)
            elog(ERROR, "ambit: SPI_connect failed in action_list_grants");

        ret = SPI_execute_with_args(
            "SELECT COALESCE("
            "  pg_catalog.jsonb_agg("
            "    pg_catalog.jsonb_build_object("
            "      'id', g.id, 'subject_id', g.subject_id, "
            "      'role_id', g.role_id, 'resource_id', g.resource_id, "
            "      'valid_from', g.valid_from, 'valid_until', g.valid_until"
            "    ) ORDER BY g.subject_id, g.role_id"
            "  ), "
            "  '[]'::jsonb"
            ") "
            "FROM ambit.grants g "
            "WHERE g.resource_id = $1",
            1, (Oid[1]){TEXTOID}, (Datum[1]){CStringGetTextDatum(resource_id)}, (char[1]){' '},
            false, 1);

        if (ret != SPI_OK_SELECT || SPI_processed != 1)
            elog(ERROR, "ambit.action_list_grants(): failed to query grants");

        {
            bool          isnull;
            Datum         d = SPI_getbinval(SPI_tuptable->vals[0], SPI_tuptable->tupdesc, 1, &isnull);
            MemoryContext oldcxt = MemoryContextSwitchTo(caller_cxt);
            result_datum = datumCopy(d, false, -1);
            MemoryContextSwitchTo(oldcxt);
        }

        SPI_finish();
    }
    PG_FINALLY();
    {
        ambit_sys_exit(&sys_ctx);
    }
    PG_END_TRY();

    pfree(resource_id);
    PG_RETURN_DATUM(result_datum);
}

/* ============================================================================
 * Action-Scoped Resource & Catalog Primitives
 * ============================================================================ */

Datum
ambit_action_create_resource(PG_FUNCTION_ARGS)
{
    char         *resource_id;
    char         *resource_type;
    char         *parent_id = NULL;
    char         *display_name = "";
    const char   *active_action;
    const char   *active_res;
    const char   *active_req_perm;
    bool          parent_allowed = false;
    AmbitSysCtx   sys_ctx;
    Datum         result_datum = (Datum) 0;
    MemoryContext caller_cxt = CurrentMemoryContext;

    if (PG_ARGISNULL(0) || PG_ARGISNULL(1))
        ereport(ERROR,
                (errcode(ERRCODE_INVALID_PARAMETER_VALUE),
                 errmsg("ambit.action_create_resource(): resource_id and resource_type cannot be NULL")));

    active_action = ambit_get_active_action();
    if (active_action == NULL)
        ereport(ERROR,
                (errcode(ERRCODE_INSUFFICIENT_PRIVILEGE),
                 errmsg("ambit: ambit.action_create_resource() may only be called inside ambit.run()")));

    resource_id = text_to_cstring(PG_GETARG_TEXT_PP(0));
    resource_type = text_to_cstring(PG_GETARG_TEXT_PP(1));
    if (!PG_ARGISNULL(2))
    {
        parent_id = text_to_cstring(PG_GETARG_TEXT_PP(2));
        if (parent_id[0] == '\0')
        {
            pfree(parent_id);
            parent_id = NULL;
        }
    }
    if (PG_NARGS() >= 4 && !PG_ARGISNULL(3))
        display_name = text_to_cstring(PG_GETARG_TEXT_PP(3));

    if (resource_id[0] == '\0' || strlen(resource_id) >= AMBIT_MAX_PRINCIPAL_LEN)
        ereport(ERROR,
                (errcode(ERRCODE_INVALID_PARAMETER_VALUE),
                 errmsg("ambit.action_create_resource(): invalid resource_id length")));

    active_res = ambit_get_active_action_resource();
    active_req_perm = ambit_get_active_action_required_permission();

    if (active_req_perm != NULL && active_req_perm[0] == '\0')
    {
        /* Root/onboarding action (required_permission == ''):
         * allow NULL parent, 'root' parent, or a parent freshly created in this action */
        if (parent_id == NULL ||
            strcmp(parent_id, "root") == 0 ||
            ambit_active_action_created_resource(parent_id))
            parent_allowed = true;
    }
    else
    {
        /* Authorized action: parent_id must match active action's resource_id,
         * be in its subtree, or be a resource freshly created in this same action */
        if (parent_id != NULL &&
            ((active_res != NULL && active_res[0] != '\0' &&
              (strcmp(parent_id, active_res) == 0 || ambit_resource_in_subtree(parent_id, active_res))) ||
             ambit_active_action_created_resource(parent_id)))
            parent_allowed = true;
    }

    if (!parent_allowed)
    {
        ereport(ERROR,
                (errcode(ERRCODE_INSUFFICIENT_PRIVILEGE),
                 errmsg("ambit.action_create_resource(): parent_id \"%s\" is not authorized by active action \"%s\"",
                        parent_id ? parent_id : "", active_action)));
    }

    ambit_create_resource_c(resource_id, parent_id, resource_type, display_name);
    ambit_active_action_record_created_resource(resource_id);
    ambit_intervals_xact_reset();

    ambit_sys_enter(&sys_ctx);
    PG_TRY();
    {
        int   ret;
        Oid   types[4] = {TEXTOID, TEXTOID, TEXTOID, TEXTOID};
        Datum vals[4];
        char  nulls[4] = {' ', ' ', ' ', ' '};

        if (SPI_connect() != SPI_OK_CONNECT)
            elog(ERROR, "ambit: SPI_connect failed in action_create_resource (result)");

        vals[0] = CStringGetTextDatum(resource_id);
        vals[1] = CStringGetTextDatum(resource_type);
        if (parent_id != NULL)
            vals[2] = CStringGetTextDatum(parent_id);
        else
        {
            vals[2] = (Datum) 0;
            nulls[2] = 'n';
        }
        vals[3] = CStringGetTextDatum(display_name);

        ret = SPI_execute_with_args(
            "SELECT pg_catalog.jsonb_build_object("
            "  'ok', true, 'id', $1, 'resource_type', $2, 'parent_id', $3, 'name', $4)",
            4, types, vals, nulls, true, 1);
        if (ret == SPI_OK_SELECT && SPI_processed == 1)
        {
            bool          isnull;
            Datum         d = SPI_getbinval(SPI_tuptable->vals[0], SPI_tuptable->tupdesc, 1, &isnull);
            MemoryContext oldcxt = MemoryContextSwitchTo(caller_cxt);
            result_datum = datumCopy(d, false, -1);
            MemoryContextSwitchTo(oldcxt);
        }
        SPI_finish();
    }
    PG_FINALLY();
    {
        ambit_sys_exit(&sys_ctx);
    }
    PG_END_TRY();

    pfree(resource_id);
    pfree(resource_type);
    if (parent_id) pfree(parent_id);
    PG_RETURN_DATUM(result_datum);
}

Datum
ambit_action_move_resource(PG_FUNCTION_ARGS)
{
    char         *resource_id;
    char         *new_parent_id = NULL;
    char          principal[AMBIT_MAX_PRINCIPAL_LEN];
    char          scope[AMBIT_MAX_PRINCIPAL_LEN];
    bool          is_admin = false;
    bool          has_scope = false;
    AmbitSysCtx   sys_ctx;
    Datum         result_datum = (Datum) 0;
    MemoryContext caller_cxt = CurrentMemoryContext;

    if (PG_ARGISNULL(0))
        ereport(ERROR,
                (errcode(ERRCODE_INVALID_PARAMETER_VALUE),
                 errmsg("ambit.action_move_resource(): resource_id cannot be NULL")));

    resource_id = text_to_cstring(PG_GETARG_TEXT_PP(0));
    if (!PG_ARGISNULL(1))
    {
        new_parent_id = text_to_cstring(PG_GETARG_TEXT_PP(1));
        if (new_parent_id[0] == '\0')
        {
            pfree(new_parent_id);
            new_parent_id = NULL;
        }
    }

    ambit_require_active_action_resource("ambit.action_move_resource", resource_id);
    ambit_resolve_principal(principal, sizeof(principal), &is_admin,
                            scope, sizeof(scope), &has_scope, true);

    ambit_sys_enter(&sys_ctx);
    PG_TRY();
    {
        int ret;

        if (SPI_connect() != SPI_OK_CONNECT)
            elog(ERROR, "ambit: SPI_connect failed in action_move_resource");

        /* Enforce allowed_scope for scoped delegate roles */
        if (!is_admin && has_scope)
        {
            bool  isnull;
            bool  in_scope = false;

            if (new_parent_id == NULL)
                ereport(ERROR,
                        (errcode(ERRCODE_INSUFFICIENT_PRIVILEGE),
                         errmsg("ambit.action_move_resource(): scoped role cannot move resource out of scope to root")));

            ret = SPI_execute_with_args(
                "SELECT (np.tin >= sc.tin AND np.tout <= sc.tout AND sc.is_active) "
                "FROM ambit.resources np, ambit.resources sc "
                "WHERE np.id = $1 AND sc.id = $2",
                2,
                (Oid[2]){TEXTOID, TEXTOID},
                (Datum[2]){CStringGetTextDatum(new_parent_id), CStringGetTextDatum(scope)},
                (char[2]){' ', ' '},
                false, 1);
            if (ret == SPI_OK_SELECT && SPI_processed == 1)
                in_scope = DatumGetBool(SPI_getbinval(SPI_tuptable->vals[0], SPI_tuptable->tupdesc, 1, &isnull)) && !isnull;

            if (!in_scope)
                ereport(ERROR,
                        (errcode(ERRCODE_INSUFFICIENT_PRIVILEGE),
                         errmsg("ambit.action_move_resource(): target parent \"%s\" is outside allowed scope \"%s\"",
                                new_parent_id, scope)));
        }

        /* Verify allowed_parents constraint */
        if (new_parent_id != NULL)
        {
            bool isnull;
            bool ok;
            ret = SPI_execute_with_args(
                "SELECT (pg_catalog.cardinality(rt.allowed_parents) = 0 OR np.resource_type = ANY(rt.allowed_parents)) "
                "FROM ambit.resources r "
                "JOIN ambit.resource_types rt ON rt.id = r.resource_type "
                "JOIN ambit.resources np ON np.id = $2 "
                "WHERE r.id = $1",
                2,
                (Oid[2]){TEXTOID, TEXTOID},
                (Datum[2]){CStringGetTextDatum(resource_id), CStringGetTextDatum(new_parent_id)},
                (char[2]){' ', ' '},
                false, 1);
            if (ret != SPI_OK_SELECT || SPI_processed != 1)
                ereport(ERROR,
                        (errcode(ERRCODE_FOREIGN_KEY_VIOLATION),
                         errmsg("ambit.action_move_resource(): resource \"%s\" or target parent \"%s\" does not exist",
                                resource_id, new_parent_id)));
            ok = DatumGetBool(SPI_getbinval(SPI_tuptable->vals[0], SPI_tuptable->tupdesc, 1, &isnull));
            if (isnull || !ok)
                ereport(ERROR,
                        (errcode(ERRCODE_CHECK_VIOLATION),
                         errmsg("ambit.action_move_resource(): resource \"%s\" is not allowed under parent \"%s\"",
                                resource_id, new_parent_id)));
        }
        else
        {
            bool isnull;
            bool ok;
            ret = SPI_execute_with_args(
                "SELECT (pg_catalog.cardinality(rt.allowed_parents) = 0) "
                "FROM ambit.resources r "
                "JOIN ambit.resource_types rt ON rt.id = r.resource_type "
                "WHERE r.id = $1",
                1, (Oid[1]){TEXTOID}, (Datum[1]){CStringGetTextDatum(resource_id)}, (char[1]){' '},
                false, 1);
            if (ret != SPI_OK_SELECT || SPI_processed != 1)
                ereport(ERROR,
                        (errcode(ERRCODE_FOREIGN_KEY_VIOLATION),
                         errmsg("ambit.action_move_resource(): resource \"%s\" does not exist", resource_id)));
            ok = DatumGetBool(SPI_getbinval(SPI_tuptable->vals[0], SPI_tuptable->tupdesc, 1, &isnull));
            if (isnull || !ok)
                ereport(ERROR,
                        (errcode(ERRCODE_CHECK_VIOLATION),
                         errmsg("ambit.action_move_resource(): resource \"%s\" cannot be moved to root", resource_id)));
        }

        {
            Oid   utypes[2] = {TEXTOID, TEXTOID};
            Datum uvals[2];
            char  unulls[2] = {' ', ' '};

            if (new_parent_id != NULL)
                uvals[0] = CStringGetTextDatum(new_parent_id);
            else
            {
                uvals[0] = (Datum) 0;
                unulls[0] = 'n';
            }
            uvals[1] = CStringGetTextDatum(resource_id);

            ret = SPI_execute_with_args(
                "UPDATE ambit.resources SET parent_id = $1 WHERE id = $2 "
                "RETURNING pg_catalog.jsonb_build_object('ok', true, 'id', id, 'parent_id', parent_id)",
                2, utypes, uvals, unulls, false, 1);
            if (ret != SPI_OK_UPDATE_RETURNING || SPI_processed != 1)
                ereport(ERROR,
                        (errcode(ERRCODE_FOREIGN_KEY_VIOLATION),
                         errmsg("ambit.action_move_resource(): resource \"%s\" does not exist", resource_id)));

            {
                bool          isnull;
                Datum         d = SPI_getbinval(SPI_tuptable->vals[0], SPI_tuptable->tupdesc, 1, &isnull);
                MemoryContext oldcxt = MemoryContextSwitchTo(caller_cxt);
                result_datum = datumCopy(d, false, -1);
                MemoryContextSwitchTo(oldcxt);
            }
        }

        SPI_finish();
    }
    PG_FINALLY();
    {
        ambit_sys_exit(&sys_ctx);
    }
    PG_END_TRY();

    ambit_intervals_xact_reset();

    pfree(resource_id);
    if (new_parent_id) pfree(new_parent_id);
    PG_RETURN_DATUM(result_datum);
}

Datum
ambit_action_set_resource_active(PG_FUNCTION_ARGS)
{
    char         *resource_id;
    bool          is_active;
    AmbitSysCtx   sys_ctx;
    Datum         result_datum = (Datum) 0;
    MemoryContext caller_cxt = CurrentMemoryContext;

    if (PG_ARGISNULL(0) || PG_ARGISNULL(1))
        ereport(ERROR,
                (errcode(ERRCODE_INVALID_PARAMETER_VALUE),
                 errmsg("ambit.action_set_resource_active(): resource_id and is_active cannot be NULL")));

    resource_id = text_to_cstring(PG_GETARG_TEXT_PP(0));
    is_active = PG_GETARG_BOOL(1);

    ambit_require_active_action_resource("ambit.action_set_resource_active", resource_id);

    ambit_sys_enter(&sys_ctx);
    PG_TRY();
    {
        int ret;
        if (SPI_connect() != SPI_OK_CONNECT)
            elog(ERROR, "ambit: SPI_connect failed in action_set_resource_active");

        ret = SPI_execute_with_args(
            "UPDATE ambit.resources SET is_active = $1 WHERE id = $2 "
            "RETURNING pg_catalog.jsonb_build_object('ok', true, 'id', id, 'is_active', is_active)",
            2,
            (Oid[2]){BOOLOID, TEXTOID},
            (Datum[2]){BoolGetDatum(is_active), CStringGetTextDatum(resource_id)},
            (char[2]){' ', ' '},
            false, 1);

        if (ret != SPI_OK_UPDATE_RETURNING || SPI_processed != 1)
            ereport(ERROR,
                    (errcode(ERRCODE_FOREIGN_KEY_VIOLATION),
                     errmsg("ambit.action_set_resource_active(): resource \"%s\" does not exist", resource_id)));

        {
            bool          isnull;
            Datum         d = SPI_getbinval(SPI_tuptable->vals[0], SPI_tuptable->tupdesc, 1, &isnull);
            MemoryContext oldcxt = MemoryContextSwitchTo(caller_cxt);
            result_datum = datumCopy(d, false, -1);
            MemoryContextSwitchTo(oldcxt);
        }

        SPI_finish();
    }
    PG_FINALLY();
    {
        ambit_sys_exit(&sys_ctx);
    }
    PG_END_TRY();

    ambit_intervals_xact_reset();

    pfree(resource_id);
    PG_RETURN_DATUM(result_datum);
}

Datum
ambit_action_update_resource_name(PG_FUNCTION_ARGS)
{
    char         *resource_id;
    char         *name;
    AmbitSysCtx   sys_ctx;
    Datum         result_datum = (Datum) 0;
    MemoryContext caller_cxt = CurrentMemoryContext;

    if (PG_ARGISNULL(0) || PG_ARGISNULL(1))
        ereport(ERROR,
                (errcode(ERRCODE_INVALID_PARAMETER_VALUE),
                 errmsg("ambit.action_update_resource_name(): resource_id and name cannot be NULL")));

    resource_id = text_to_cstring(PG_GETARG_TEXT_PP(0));
    name = text_to_cstring(PG_GETARG_TEXT_PP(1));

    ambit_require_active_action_resource("ambit.action_update_resource_name", resource_id);

    ambit_sys_enter(&sys_ctx);
    PG_TRY();
    {
        int ret;
        if (SPI_connect() != SPI_OK_CONNECT)
            elog(ERROR, "ambit: SPI_connect failed in action_update_resource_name");

        ret = SPI_execute_with_args(
            "UPDATE ambit.resources SET name = $1 WHERE id = $2 "
            "RETURNING pg_catalog.jsonb_build_object('ok', true, 'id', id, 'name', name)",
            2,
            (Oid[2]){TEXTOID, TEXTOID},
            (Datum[2]){CStringGetTextDatum(name), CStringGetTextDatum(resource_id)},
            (char[2]){' ', ' '},
            false, 1);

        if (ret != SPI_OK_UPDATE_RETURNING || SPI_processed != 1)
            ereport(ERROR,
                    (errcode(ERRCODE_FOREIGN_KEY_VIOLATION),
                     errmsg("ambit.action_update_resource_name(): resource \"%s\" does not exist", resource_id)));

        {
            bool          isnull;
            Datum         d = SPI_getbinval(SPI_tuptable->vals[0], SPI_tuptable->tupdesc, 1, &isnull);
            MemoryContext oldcxt = MemoryContextSwitchTo(caller_cxt);
            result_datum = datumCopy(d, false, -1);
            MemoryContextSwitchTo(oldcxt);
        }

        SPI_finish();
    }
    PG_FINALLY();
    {
        ambit_sys_exit(&sys_ctx);
    }
    PG_END_TRY();

    pfree(resource_id);
    pfree(name);
    PG_RETURN_DATUM(result_datum);
}

Datum
ambit_action_upsert_principal(PG_FUNCTION_ARGS)
{
    char         *principal_id;
    char         *kind;
    char         *display_name = NULL;
    bool          is_active = true;
    AmbitSysCtx   sys_ctx;
    Datum         result_datum = (Datum) 0;
    MemoryContext caller_cxt = CurrentMemoryContext;

    ambit_require_catalog_action("ambit.action_upsert_principal");

    if (PG_ARGISNULL(0) || PG_ARGISNULL(1))
        ereport(ERROR,
                (errcode(ERRCODE_INVALID_PARAMETER_VALUE),
                 errmsg("ambit.action_upsert_principal(): principal_id and kind cannot be NULL")));

    principal_id = text_to_cstring(PG_GETARG_TEXT_PP(0));
    kind = text_to_cstring(PG_GETARG_TEXT_PP(1));
    if (PG_NARGS() >= 3 && !PG_ARGISNULL(2))
        display_name = text_to_cstring(PG_GETARG_TEXT_PP(2));
    if (PG_NARGS() >= 4 && !PG_ARGISNULL(3))
        is_active = PG_GETARG_BOOL(3);

    if (principal_id[0] == '\0' || strlen(principal_id) >= AMBIT_MAX_PRINCIPAL_LEN)
        ereport(ERROR,
                (errcode(ERRCODE_INVALID_PARAMETER_VALUE),
                 errmsg("ambit.action_upsert_principal(): invalid principal_id length")));

    if (strcmp(kind, "user") != 0 && strcmp(kind, "group") != 0 &&
        strcmp(kind, "service") != 0 && strcmp(kind, "service_account") != 0 &&
        strcmp(kind, "agent") != 0)
        ereport(ERROR,
                (errcode(ERRCODE_CHECK_VIOLATION),
                 errmsg("ambit.action_upsert_principal(): invalid principal kind \"%s\"", kind)));

    ambit_sys_enter(&sys_ctx);
    PG_TRY();
    {
        int   ret;
        Oid   types[4] = {TEXTOID, TEXTOID, TEXTOID, BOOLOID};
        Datum vals[4];
        char  nulls[4] = {' ', ' ', ' ', ' '};

        if (SPI_connect() != SPI_OK_CONNECT)
            elog(ERROR, "ambit: SPI_connect failed in action_upsert_principal");

        vals[0] = CStringGetTextDatum(principal_id);
        vals[1] = CStringGetTextDatum(kind);
        if (display_name != NULL)
            vals[2] = CStringGetTextDatum(display_name);
        else
        {
            vals[2] = (Datum) 0;
            nulls[2] = 'n';
        }
        vals[3] = BoolGetDatum(is_active);

        ret = SPI_execute_with_args(
            "INSERT INTO ambit.principals (id, principal_type, display_name, is_active) "
            "VALUES ($1, $2, COALESCE($3, ''), $4) "
            "ON CONFLICT (id) DO UPDATE "
            "SET principal_type = EXCLUDED.principal_type, "
            "    display_name   = CASE WHEN $3 IS NOT NULL THEN EXCLUDED.display_name ELSE ambit.principals.display_name END, "
            "    is_active      = EXCLUDED.is_active "
            "RETURNING pg_catalog.jsonb_build_object("
            "  'ok', true, 'id', id, 'principal_type', principal_type, "
            "  'display_name', display_name, 'is_active', is_active)",
            4, types, vals, nulls, false, 1);

        if (ret != SPI_OK_INSERT_RETURNING || SPI_processed != 1)
            elog(ERROR, "ambit.action_upsert_principal(): failed to upsert principal");

        {
            bool          isnull;
            Datum         d = SPI_getbinval(SPI_tuptable->vals[0], SPI_tuptable->tupdesc, 1, &isnull);
            MemoryContext oldcxt = MemoryContextSwitchTo(caller_cxt);
            result_datum = datumCopy(d, false, -1);
            MemoryContextSwitchTo(oldcxt);
        }

        SPI_finish();
    }
    PG_FINALLY();
    {
        ambit_sys_exit(&sys_ctx);
    }
    PG_END_TRY();

    ambit_intervals_xact_reset();

    pfree(principal_id);
    pfree(kind);
    if (display_name) pfree(display_name);
    PG_RETURN_DATUM(result_datum);
}

Datum
ambit_action_add_group_member(PG_FUNCTION_ARGS)
{
    char         *group_id;
    char         *member_id;
    AmbitSysCtx   sys_ctx;
    bool          added = false;
    Datum         result_datum = (Datum) 0;
    MemoryContext caller_cxt = CurrentMemoryContext;

    ambit_require_catalog_action("ambit.action_add_group_member");

    if (PG_ARGISNULL(0) || PG_ARGISNULL(1))
        ereport(ERROR,
                (errcode(ERRCODE_INVALID_PARAMETER_VALUE),
                 errmsg("ambit.action_add_group_member(): group_id and member_id cannot be NULL")));

    group_id = text_to_cstring(PG_GETARG_TEXT_PP(0));
    member_id = text_to_cstring(PG_GETARG_TEXT_PP(1));

    if (strcmp(group_id, member_id) == 0)
        ereport(ERROR,
                (errcode(ERRCODE_CHECK_VIOLATION),
                 errmsg("ambit.action_add_group_member(): group \"%s\" cannot be a member of itself", group_id)));

    ambit_sys_enter(&sys_ctx);
    PG_TRY();
    {
        int ret;
        if (SPI_connect() != SPI_OK_CONNECT)
            elog(ERROR, "ambit: SPI_connect failed in action_add_group_member");

        ret = SPI_execute_with_args(
            "SELECT 1 FROM ambit.principals WHERE id = $1 AND principal_type = 'group'",
            1, (Oid[1]){TEXTOID}, (Datum[1]){CStringGetTextDatum(group_id)}, (char[1]){' '},
            false, 1);
        if (ret != SPI_OK_SELECT || SPI_processed != 1)
            ereport(ERROR,
                    (errcode(ERRCODE_FOREIGN_KEY_VIOLATION),
                     errmsg("ambit.action_add_group_member(): group principal \"%s\" does not exist", group_id)));

        ret = SPI_execute_with_args(
            "SELECT 1 FROM ambit.principals WHERE id = $1",
            1, (Oid[1]){TEXTOID}, (Datum[1]){CStringGetTextDatum(member_id)}, (char[1]){' '},
            false, 1);
        if (ret != SPI_OK_SELECT || SPI_processed != 1)
            ereport(ERROR,
                    (errcode(ERRCODE_FOREIGN_KEY_VIOLATION),
                     errmsg("ambit.action_add_group_member(): member principal \"%s\" does not exist", member_id)));

        ret = SPI_execute_with_args(
            "INSERT INTO ambit.group_members (group_id, member_id) VALUES ($1, $2) "
            "ON CONFLICT (group_id, member_id) DO NOTHING",
            2,
            (Oid[2]){TEXTOID, TEXTOID},
            (Datum[2]){CStringGetTextDatum(group_id), CStringGetTextDatum(member_id)},
            (char[2]){' ', ' '},
            false, 0);
        if (ret != SPI_OK_INSERT)
            elog(ERROR, "ambit.action_add_group_member(): failed to insert group member");
        added = (SPI_processed > 0);

        ret = SPI_execute_with_args(
            "SELECT pg_catalog.jsonb_build_object('ok', true, 'group_id', $1, 'member_id', $2, 'added', $3)",
            3,
            (Oid[3]){TEXTOID, TEXTOID, BOOLOID},
            (Datum[3]){CStringGetTextDatum(group_id), CStringGetTextDatum(member_id), BoolGetDatum(added)},
            (char[3]){' ', ' ', ' '},
            true, 1);
        if (ret == SPI_OK_SELECT && SPI_processed == 1)
        {
            bool          isnull;
            Datum         d = SPI_getbinval(SPI_tuptable->vals[0], SPI_tuptable->tupdesc, 1, &isnull);
            MemoryContext oldcxt = MemoryContextSwitchTo(caller_cxt);
            result_datum = datumCopy(d, false, -1);
            MemoryContextSwitchTo(oldcxt);
        }

        SPI_finish();
    }
    PG_FINALLY();
    {
        ambit_sys_exit(&sys_ctx);
    }
    PG_END_TRY();

    ambit_intervals_xact_reset();

    pfree(group_id);
    pfree(member_id);
    PG_RETURN_DATUM(result_datum);
}

Datum
ambit_action_remove_group_member(PG_FUNCTION_ARGS)
{
    char         *group_id;
    char         *member_id;
    AmbitSysCtx   sys_ctx;
    uint64        removed = 0;
    Datum         result_datum = (Datum) 0;
    MemoryContext caller_cxt = CurrentMemoryContext;

    ambit_require_catalog_action("ambit.action_remove_group_member");

    if (PG_ARGISNULL(0) || PG_ARGISNULL(1))
        ereport(ERROR,
                (errcode(ERRCODE_INVALID_PARAMETER_VALUE),
                 errmsg("ambit.action_remove_group_member(): group_id and member_id cannot be NULL")));

    group_id = text_to_cstring(PG_GETARG_TEXT_PP(0));
    member_id = text_to_cstring(PG_GETARG_TEXT_PP(1));

    ambit_sys_enter(&sys_ctx);
    PG_TRY();
    {
        int ret;
        if (SPI_connect() != SPI_OK_CONNECT)
            elog(ERROR, "ambit: SPI_connect failed in action_remove_group_member");

        ret = SPI_execute_with_args(
            "DELETE FROM ambit.group_members WHERE group_id = $1 AND member_id = $2",
            2,
            (Oid[2]){TEXTOID, TEXTOID},
            (Datum[2]){CStringGetTextDatum(group_id), CStringGetTextDatum(member_id)},
            (char[2]){' ', ' '},
            false, 0);
        if (ret != SPI_OK_DELETE)
            elog(ERROR, "ambit.action_remove_group_member(): failed to remove group member");
        removed = SPI_processed;

        ret = SPI_execute_with_args(
            "SELECT pg_catalog.jsonb_build_object('ok', true, 'group_id', $1, 'member_id', $2, 'removed', $3)",
            3,
            (Oid[3]){TEXTOID, TEXTOID, INT8OID},
            (Datum[3]){CStringGetTextDatum(group_id), CStringGetTextDatum(member_id), Int64GetDatum((int64) removed)},
            (char[3]){' ', ' ', ' '},
            true, 1);
        if (ret == SPI_OK_SELECT && SPI_processed == 1)
        {
            bool          isnull;
            Datum         d = SPI_getbinval(SPI_tuptable->vals[0], SPI_tuptable->tupdesc, 1, &isnull);
            MemoryContext oldcxt = MemoryContextSwitchTo(caller_cxt);
            result_datum = datumCopy(d, false, -1);
            MemoryContextSwitchTo(oldcxt);
        }

        SPI_finish();
    }
    PG_FINALLY();
    {
        ambit_sys_exit(&sys_ctx);
    }
    PG_END_TRY();

    ambit_intervals_xact_reset();

    pfree(group_id);
    pfree(member_id);
    PG_RETURN_DATUM(result_datum);
}

Datum
ambit_action_upsert_role(PG_FUNCTION_ARGS)
{
    char         *role_key;
    bool          has_perms = !PG_ARGISNULL(1);
    Datum         perms_datum = has_perms ? PG_GETARG_DATUM(1) : (Datum) 0;
    char         *display_name = NULL;
    AmbitSysCtx   sys_ctx;
    uint64        perm_count = 0;
    Datum         result_datum = (Datum) 0;
    MemoryContext caller_cxt = CurrentMemoryContext;

    ambit_require_catalog_action("ambit.action_upsert_role");

    if (PG_ARGISNULL(0))
        ereport(ERROR,
                (errcode(ERRCODE_INVALID_PARAMETER_VALUE),
                 errmsg("ambit.action_upsert_role(): role_key cannot be NULL")));

    role_key = text_to_cstring(PG_GETARG_TEXT_PP(0));
    if (PG_NARGS() >= 3 && !PG_ARGISNULL(2))
        display_name = text_to_cstring(PG_GETARG_TEXT_PP(2));
    if (role_key[0] == '\0' || strlen(role_key) >= AMBIT_MAX_PRINCIPAL_LEN)
        ereport(ERROR,
                (errcode(ERRCODE_INVALID_PARAMETER_VALUE),
                 errmsg("ambit.action_upsert_role(): invalid role_key length")));

    if (strncmp(role_key, "__", 2) == 0 ||
        strncmp(role_key, "ambit:", 6) == 0 ||
        strncmp(role_key, "ambit_sys", 9) == 0)
        ereport(ERROR,
                (errcode(ERRCODE_INSUFFICIENT_PRIVILEGE),
                 errmsg("ambit.action_upsert_role(): reserved role key \"%s\" is not permitted", role_key)));

    ambit_sys_enter(&sys_ctx);
    PG_TRY();
    {
        int   ret;
        Oid   rtypes[2] = {TEXTOID, TEXTOID};
        Datum rvals[2];
        char  rnulls[2] = {' ', ' '};

        if (SPI_connect() != SPI_OK_CONNECT)
            elog(ERROR, "ambit: SPI_connect failed in action_upsert_role");

        rvals[0] = CStringGetTextDatum(role_key);
        if (display_name != NULL)
            rvals[1] = CStringGetTextDatum(display_name);
        else
        {
            rvals[1] = (Datum) 0;
            rnulls[1] = 'n';
        }

        ret = SPI_execute_with_args(
            "INSERT INTO ambit.roles (id, name) VALUES ($1, COALESCE($2, $1)) "
            "ON CONFLICT (id) DO UPDATE SET name = CASE WHEN $2 IS NOT NULL THEN EXCLUDED.name ELSE ambit.roles.name END",
            2, rtypes, rvals, rnulls, false, 0);
        if (ret != SPI_OK_INSERT)
            elog(ERROR, "ambit.action_upsert_role(): failed to upsert role");

        ret = SPI_execute_with_args(
            "DELETE FROM ambit.role_permissions WHERE role_id = $1",
            1, (Oid[1]){TEXTOID}, (Datum[1]){CStringGetTextDatum(role_key)}, (char[1]){' '},
            false, 0);
        if (ret != SPI_OK_DELETE)
            elog(ERROR, "ambit.action_upsert_role(): failed to clear existing role permissions");

        if (has_perms)
        {
            ret = SPI_execute_with_args(
                "INSERT INTO ambit.role_permissions (role_id, permission_id) "
                "SELECT DISTINCT $1, p "
                "FROM pg_catalog.unnest($2::text[]) AS p "
                "WHERE p IS NOT NULL AND p <> ''",
                2,
                (Oid[2]){TEXTOID, TEXTARRAYOID},
                (Datum[2]){CStringGetTextDatum(role_key), perms_datum},
                (char[2]){' ', ' '},
                false, 0);
            if (ret != SPI_OK_INSERT)
                elog(ERROR, "ambit.action_upsert_role(): failed to insert role permissions");
            perm_count = SPI_processed;
        }

        ret = SPI_execute_with_args(
            "SELECT pg_catalog.jsonb_build_object('ok', true, 'role_id', $1, 'permission_count', $2)",
            2,
            (Oid[2]){TEXTOID, INT8OID},
            (Datum[2]){CStringGetTextDatum(role_key), Int64GetDatum((int64) perm_count)},
            (char[2]){' ', ' '},
            true, 1);
        if (ret == SPI_OK_SELECT && SPI_processed == 1)
        {
            bool          isnull;
            Datum         d = SPI_getbinval(SPI_tuptable->vals[0], SPI_tuptable->tupdesc, 1, &isnull);
            MemoryContext oldcxt = MemoryContextSwitchTo(caller_cxt);
            result_datum = datumCopy(d, false, -1);
            MemoryContextSwitchTo(oldcxt);
        }

        SPI_finish();
    }
    PG_FINALLY();
    {
        ambit_sys_exit(&sys_ctx);
    }
    PG_END_TRY();

    ambit_intervals_xact_reset();

    pfree(role_key);
    if (display_name) pfree(display_name);
    PG_RETURN_DATUM(result_datum);
}

Datum
ambit_action_delete_role(PG_FUNCTION_ARGS)
{
    char         *role_key;
    AmbitSysCtx   sys_ctx;
    uint64        deleted = 0;
    Datum         result_datum = (Datum) 0;
    MemoryContext caller_cxt = CurrentMemoryContext;

    ambit_require_catalog_action("ambit.action_delete_role");

    if (PG_ARGISNULL(0))
        ereport(ERROR,
                (errcode(ERRCODE_INVALID_PARAMETER_VALUE),
                 errmsg("ambit.action_delete_role(): role_key cannot be NULL")));

    role_key = text_to_cstring(PG_GETARG_TEXT_PP(0));

    ambit_sys_enter(&sys_ctx);
    PG_TRY();
    {
        int ret;
        if (SPI_connect() != SPI_OK_CONNECT)
            elog(ERROR, "ambit: SPI_connect failed in action_delete_role");

        ret = SPI_execute_with_args(
            "DELETE FROM ambit.roles WHERE id = $1",
            1, (Oid[1]){TEXTOID}, (Datum[1]){CStringGetTextDatum(role_key)}, (char[1]){' '},
            false, 0);
        if (ret != SPI_OK_DELETE)
            elog(ERROR, "ambit.action_delete_role(): failed to delete role");
        deleted = SPI_processed;

        ret = SPI_execute_with_args(
            "SELECT pg_catalog.jsonb_build_object('ok', true, 'role_id', $1, 'deleted', $2)",
            2,
            (Oid[2]){TEXTOID, INT8OID},
            (Datum[2]){CStringGetTextDatum(role_key), Int64GetDatum((int64) deleted)},
            (char[2]){' ', ' '},
            true, 1);
        if (ret == SPI_OK_SELECT && SPI_processed == 1)
        {
            bool          isnull;
            Datum         d = SPI_getbinval(SPI_tuptable->vals[0], SPI_tuptable->tupdesc, 1, &isnull);
            MemoryContext oldcxt = MemoryContextSwitchTo(caller_cxt);
            result_datum = datumCopy(d, false, -1);
            MemoryContextSwitchTo(oldcxt);
        }

        SPI_finish();
    }
    PG_FINALLY();
    {
        ambit_sys_exit(&sys_ctx);
    }
    PG_END_TRY();

    ambit_intervals_xact_reset();

    pfree(role_key);
    PG_RETURN_DATUM(result_datum);
}

Datum
ambit_action_query_grants(PG_FUNCTION_ARGS)
{
    AmbitSysCtx   sys_ctx;
    Datum         result_datum = (Datum) 0;
    MemoryContext caller_cxt = CurrentMemoryContext;
    Oid           types[3] = {TEXTARRAYOID, TEXTARRAYOID, TEXTARRAYOID};
    Datum         vals[3] = {0, 0, 0};
    char          nulls[3] = {'n', 'n', 'n'};

    ambit_require_catalog_action("ambit.action_query_grants");

    if (PG_NARGS() >= 1 && !PG_ARGISNULL(0)) { vals[0] = PG_GETARG_DATUM(0); nulls[0] = ' '; }
    if (PG_NARGS() >= 2 && !PG_ARGISNULL(1)) { vals[1] = PG_GETARG_DATUM(1); nulls[1] = ' '; }
    if (PG_NARGS() >= 3 && !PG_ARGISNULL(2)) { vals[2] = PG_GETARG_DATUM(2); nulls[2] = ' '; }

    ambit_sys_enter(&sys_ctx);
    PG_TRY();
    {
        int ret;
        if (SPI_connect() != SPI_OK_CONNECT)
            elog(ERROR, "ambit: SPI_connect failed in action_query_grants");

        ret = SPI_execute_with_args(
            "SELECT COALESCE("
            "  pg_catalog.jsonb_agg("
            "    pg_catalog.jsonb_build_object("
            "      'id', g.id, 'subject_id', g.subject_id, "
            "      'role_id', g.role_id, 'resource_id', g.resource_id, "
            "      'valid_from', g.valid_from, 'valid_until', g.valid_until"
            "    ) ORDER BY g.resource_id, g.subject_id, g.role_id"
            "  ), "
            "  '[]'::jsonb"
            ") "
            "FROM ambit.grants g "
            "WHERE ($1::text[] IS NULL OR g.resource_id = ANY($1)) "
            "  AND ($2::text[] IS NULL OR g.subject_id = ANY($2)) "
            "  AND ($3::text[] IS NULL OR g.role_id = ANY($3))",
            3, types, vals, nulls, false, 1);

        if (ret != SPI_OK_SELECT || SPI_processed != 1)
            elog(ERROR, "ambit.action_query_grants(): failed to query grants");

        {
            bool          isnull;
            Datum         d = SPI_getbinval(SPI_tuptable->vals[0], SPI_tuptable->tupdesc, 1, &isnull);
            MemoryContext oldcxt = MemoryContextSwitchTo(caller_cxt);
            result_datum = datumCopy(d, false, -1);
            MemoryContextSwitchTo(oldcxt);
        }

        SPI_finish();
    }
    PG_FINALLY();
    {
        ambit_sys_exit(&sys_ctx);
    }
    PG_END_TRY();

    PG_RETURN_DATUM(result_datum);
}

Datum
ambit_action_list_group_members(PG_FUNCTION_ARGS)
{
    AmbitSysCtx   sys_ctx;
    Datum         result_datum = (Datum) 0;
    MemoryContext caller_cxt = CurrentMemoryContext;
    Oid           types[2] = {TEXTARRAYOID, TEXTARRAYOID};
    Datum         vals[2] = {0, 0};
    char          nulls[2] = {'n', 'n'};

    ambit_require_catalog_action("ambit.action_list_group_members");

    if (PG_NARGS() >= 1 && !PG_ARGISNULL(0)) { vals[0] = PG_GETARG_DATUM(0); nulls[0] = ' '; }
    if (PG_NARGS() >= 2 && !PG_ARGISNULL(1)) { vals[1] = PG_GETARG_DATUM(1); nulls[1] = ' '; }

    ambit_sys_enter(&sys_ctx);
    PG_TRY();
    {
        int ret;
        if (SPI_connect() != SPI_OK_CONNECT)
            elog(ERROR, "ambit: SPI_connect failed in action_list_group_members");

        ret = SPI_execute_with_args(
            "SELECT COALESCE("
            "  pg_catalog.jsonb_agg("
            "    pg_catalog.jsonb_build_object('group_id', gm.group_id, 'member_id', gm.member_id) "
            "    ORDER BY gm.group_id, gm.member_id"
            "  ), "
            "  '[]'::jsonb"
            ") "
            "FROM ambit.group_members gm "
            "WHERE ($1::text[] IS NULL OR gm.group_id = ANY($1)) "
            "  AND ($2::text[] IS NULL OR gm.member_id = ANY($2))",
            2, types, vals, nulls, false, 1);

        if (ret != SPI_OK_SELECT || SPI_processed != 1)
            elog(ERROR, "ambit.action_list_group_members(): failed to query group members");

        {
            bool          isnull;
            Datum         d = SPI_getbinval(SPI_tuptable->vals[0], SPI_tuptable->tupdesc, 1, &isnull);
            MemoryContext oldcxt = MemoryContextSwitchTo(caller_cxt);
            result_datum = datumCopy(d, false, -1);
            MemoryContextSwitchTo(oldcxt);
        }

        SPI_finish();
    }
    PG_FINALLY();
    {
        ambit_sys_exit(&sys_ctx);
    }
    PG_END_TRY();

    PG_RETURN_DATUM(result_datum);
}

Datum
ambit_action_list_principals(PG_FUNCTION_ARGS)
{
    AmbitSysCtx   sys_ctx;
    Datum         result_datum = (Datum) 0;
    MemoryContext caller_cxt = CurrentMemoryContext;
    Oid           types[2] = {TEXTARRAYOID, TEXTOID};
    Datum         vals[2] = {0, 0};
    char          nulls[2] = {'n', 'n'};

    ambit_require_catalog_action("ambit.action_list_principals");

    if (PG_NARGS() >= 1 && !PG_ARGISNULL(0)) { vals[0] = PG_GETARG_DATUM(0); nulls[0] = ' '; }
    if (PG_NARGS() >= 2 && !PG_ARGISNULL(1)) { vals[1] = PG_GETARG_DATUM(1); nulls[1] = ' '; }

    ambit_sys_enter(&sys_ctx);
    PG_TRY();
    {
        int ret;
        if (SPI_connect() != SPI_OK_CONNECT)
            elog(ERROR, "ambit: SPI_connect failed in action_list_principals");

        ret = SPI_execute_with_args(
            "SELECT COALESCE("
            "  pg_catalog.jsonb_agg("
            "    pg_catalog.jsonb_build_object("
            "      'id', p.id, 'principal_type', p.principal_type, "
            "      'display_name', p.display_name, 'is_active', p.is_active"
            "    ) ORDER BY p.id"
            "  ), "
            "  '[]'::jsonb"
            ") "
            "FROM ambit.principals p "
            "WHERE ($1::text[] IS NULL OR p.id = ANY($1)) "
            "  AND ($2::text IS NULL OR p.principal_type = $2)",
            2, types, vals, nulls, false, 1);

        if (ret != SPI_OK_SELECT || SPI_processed != 1)
            elog(ERROR, "ambit.action_list_principals(): failed to query principals");

        {
            bool          isnull;
            Datum         d = SPI_getbinval(SPI_tuptable->vals[0], SPI_tuptable->tupdesc, 1, &isnull);
            MemoryContext oldcxt = MemoryContextSwitchTo(caller_cxt);
            result_datum = datumCopy(d, false, -1);
            MemoryContextSwitchTo(oldcxt);
        }

        SPI_finish();
    }
    PG_FINALLY();
    {
        ambit_sys_exit(&sys_ctx);
    }
    PG_END_TRY();

    PG_RETURN_DATUM(result_datum);
}

Datum
ambit_action_list_roles(PG_FUNCTION_ARGS)
{
    AmbitSysCtx   sys_ctx;
    Datum         result_datum = (Datum) 0;
    MemoryContext caller_cxt = CurrentMemoryContext;
    Oid           types[1] = {TEXTARRAYOID};
    Datum         vals[1] = {0};
    char          nulls[1] = {'n'};

    ambit_require_catalog_action("ambit.action_list_roles");

    if (PG_NARGS() >= 1 && !PG_ARGISNULL(0)) { vals[0] = PG_GETARG_DATUM(0); nulls[0] = ' '; }

    ambit_sys_enter(&sys_ctx);
    PG_TRY();
    {
        int ret;
        if (SPI_connect() != SPI_OK_CONNECT)
            elog(ERROR, "ambit: SPI_connect failed in action_list_roles");

        ret = SPI_execute_with_args(
            "SELECT COALESCE("
            "  pg_catalog.jsonb_agg("
            "    pg_catalog.jsonb_build_object("
            "      'id', r.id, 'name', r.name, "
            "      'permissions', COALESCE(("
            "        SELECT pg_catalog.jsonb_agg(rp.permission_id ORDER BY rp.permission_id) "
            "        FROM ambit.role_permissions rp WHERE rp.role_id = r.id"
            "      ), '[]'::jsonb)"
            "    ) ORDER BY r.id"
            "  ), "
            "  '[]'::jsonb"
            ") "
            "FROM ambit.roles r "
            "WHERE ($1::text[] IS NULL OR r.id = ANY($1))",
            1, types, vals, nulls, false, 1);

        if (ret != SPI_OK_SELECT || SPI_processed != 1)
            elog(ERROR, "ambit.action_list_roles(): failed to query roles");

        {
            bool          isnull;
            Datum         d = SPI_getbinval(SPI_tuptable->vals[0], SPI_tuptable->tupdesc, 1, &isnull);
            MemoryContext oldcxt = MemoryContextSwitchTo(caller_cxt);
            result_datum = datumCopy(d, false, -1);
            MemoryContextSwitchTo(oldcxt);
        }

        SPI_finish();
    }
    PG_FINALLY();
    {
        ambit_sys_exit(&sys_ctx);
    }
    PG_END_TRY();

    PG_RETURN_DATUM(result_datum);
}

Datum
ambit_action_list_resources(PG_FUNCTION_ARGS)
{
    AmbitSysCtx   sys_ctx;
    Datum         result_datum = (Datum) 0;
    MemoryContext caller_cxt = CurrentMemoryContext;
    Oid           types[3] = {TEXTARRAYOID, TEXTOID, TEXTOID};
    Datum         vals[3] = {0, 0, 0};
    char          nulls[3] = {'n', 'n', 'n'};

    ambit_require_catalog_action("ambit.action_list_resources");

    if (PG_NARGS() >= 1 && !PG_ARGISNULL(0)) { vals[0] = PG_GETARG_DATUM(0); nulls[0] = ' '; }
    if (PG_NARGS() >= 2 && !PG_ARGISNULL(1)) { vals[1] = PG_GETARG_DATUM(1); nulls[1] = ' '; }
    if (PG_NARGS() >= 3 && !PG_ARGISNULL(2)) { vals[2] = PG_GETARG_DATUM(2); nulls[2] = ' '; }

    ambit_sys_enter(&sys_ctx);
    PG_TRY();
    {
        int ret;
        if (SPI_connect() != SPI_OK_CONNECT)
            elog(ERROR, "ambit: SPI_connect failed in action_list_resources");

        ret = SPI_execute_with_args(
            "SELECT COALESCE("
            "  pg_catalog.jsonb_agg("
            "    pg_catalog.jsonb_build_object("
            "      'id', r.id, 'parent_id', r.parent_id, "
            "      'resource_type', r.resource_type, 'name', r.name, 'is_active', r.is_active"
            "    ) ORDER BY r.id"
            "  ), "
            "  '[]'::jsonb"
            ") "
            "FROM ambit.resources r "
            "WHERE ($1::text[] IS NULL OR r.id = ANY($1)) "
            "  AND ($2::text IS NULL OR r.parent_id = $2) "
            "  AND ($3::text IS NULL OR r.resource_type = $3)",
            3, types, vals, nulls, false, 1);

        if (ret != SPI_OK_SELECT || SPI_processed != 1)
            elog(ERROR, "ambit.action_list_resources(): failed to query resources");

        {
            bool          isnull;
            Datum         d = SPI_getbinval(SPI_tuptable->vals[0], SPI_tuptable->tupdesc, 1, &isnull);
            MemoryContext oldcxt = MemoryContextSwitchTo(caller_cxt);
            result_datum = datumCopy(d, false, -1);
            MemoryContextSwitchTo(oldcxt);
        }

        SPI_finish();
    }
    PG_FINALLY();
    {
        ambit_sys_exit(&sys_ctx);
    }
    PG_END_TRY();

    PG_RETURN_DATUM(result_datum);
}

Datum
ambit_action_get_subtree_resource_ids(PG_FUNCTION_ARGS)
{
    char         *root_id;
    AmbitSysCtx   sys_ctx;
    Datum         result_datum = (Datum) 0;
    MemoryContext caller_cxt = CurrentMemoryContext;

    ambit_require_catalog_action("ambit.action_get_subtree_resource_ids");

    if (PG_ARGISNULL(0))
        ereport(ERROR,
                (errcode(ERRCODE_INVALID_PARAMETER_VALUE),
                 errmsg("ambit.action_get_subtree_resource_ids(): root_resource_id cannot be NULL")));

    root_id = text_to_cstring(PG_GETARG_TEXT_PP(0));

    ambit_sys_enter(&sys_ctx);
    PG_TRY();
    {
        int ret;
        if (SPI_connect() != SPI_OK_CONNECT)
            elog(ERROR, "ambit: SPI_connect failed in action_get_subtree_resource_ids");

        ret = SPI_execute_with_args(
            "WITH RECURSIVE tree(id) AS ("
            "  SELECT r.id FROM ambit.resources r WHERE r.id = $1 "
            "  UNION ALL "
            "  SELECT c.id FROM ambit.resources c JOIN tree t ON c.parent_id = t.id"
            ") "
            "SELECT COALESCE(pg_catalog.jsonb_agg(id ORDER BY id), '[]'::jsonb) FROM tree",
            1, (Oid[1]){TEXTOID}, (Datum[1]){CStringGetTextDatum(root_id)}, (char[1]){' '},
            false, 1);

        if (ret != SPI_OK_SELECT || SPI_processed != 1)
            elog(ERROR, "ambit.action_get_subtree_resource_ids(): failed to query subtree");

        {
            bool          isnull;
            Datum         d = SPI_getbinval(SPI_tuptable->vals[0], SPI_tuptable->tupdesc, 1, &isnull);
            MemoryContext oldcxt = MemoryContextSwitchTo(caller_cxt);
            result_datum = datumCopy(d, false, -1);
            MemoryContextSwitchTo(oldcxt);
        }

        SPI_finish();
    }
    PG_FINALLY();
    {
        ambit_sys_exit(&sys_ctx);
    }
    PG_END_TRY();

    pfree(root_id);
    PG_RETURN_DATUM(result_datum);
}

Datum
ambit_action_revoke_grants(PG_FUNCTION_ARGS)
{
    AmbitSysCtx   sys_ctx;
    uint64        revoked = 0;
    char          json_buf[128];
    Datum         result_datum;
    Oid           types[3] = {TEXTARRAYOID, TEXTARRAYOID, TEXTARRAYOID};
    Datum         vals[3] = {0, 0, 0};
    char          nulls[3] = {'n', 'n', 'n'};

    ambit_require_catalog_action("ambit.action_revoke_grants");

    if (PG_NARGS() >= 1 && !PG_ARGISNULL(0)) { vals[0] = PG_GETARG_DATUM(0); nulls[0] = ' '; }
    if (PG_NARGS() >= 2 && !PG_ARGISNULL(1)) { vals[1] = PG_GETARG_DATUM(1); nulls[1] = ' '; }
    if (PG_NARGS() >= 3 && !PG_ARGISNULL(2)) { vals[2] = PG_GETARG_DATUM(2); nulls[2] = ' '; }

    if (nulls[0] == 'n' && nulls[1] == 'n' && nulls[2] == 'n')
        ereport(ERROR,
                (errcode(ERRCODE_INVALID_PARAMETER_VALUE),
                 errmsg("ambit.action_revoke_grants(): at least one filter (resource_ids, subject_ids, or role_keys) must be non-NULL")));

    ambit_sys_enter(&sys_ctx);
    PG_TRY();
    {
        int ret;
        if (SPI_connect() != SPI_OK_CONNECT)
            elog(ERROR, "ambit: SPI_connect failed in action_revoke_grants");

        ret = SPI_execute_with_args(
            "DELETE FROM ambit.grants g "
            "WHERE ($1::text[] IS NULL OR g.resource_id = ANY($1)) "
            "  AND ($2::text[] IS NULL OR g.subject_id = ANY($2)) "
            "  AND ($3::text[] IS NULL OR g.role_id = ANY($3))",
            3, types, vals, nulls, false, 0);

        if (ret != SPI_OK_DELETE)
            elog(ERROR, "ambit.action_revoke_grants(): failed to delete grants");

        revoked = SPI_processed;
        SPI_finish();
    }
    PG_FINALLY();
    {
        ambit_sys_exit(&sys_ctx);
    }
    PG_END_TRY();

    ambit_intervals_xact_reset();

    snprintf(json_buf, sizeof(json_buf), "{\"ok\": true, \"revoked\": %llu}",
             (unsigned long long) revoked);
    result_datum = DirectFunctionCall1(jsonb_in, CStringGetDatum(json_buf));
    PG_RETURN_DATUM(result_datum);
}
