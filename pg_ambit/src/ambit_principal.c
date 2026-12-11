/*
 * Copyright (c) 2026 Genius Technology, Inc.
 * SPDX-License-Identifier: AGPL-3.0-only OR LicenseRef-AmbitDB-Commercial
 */
#include "ambit.h"

#include "access/xact.h"
#include "catalog/pg_authid.h"
#include "catalog/pg_database.h"
#include "catalog/pg_type.h"
#include "utils/acl.h"
#include "utils/guc.h"
#include "utils/lsyscache.h"

/*
 * Tamper-proof active delegate principal stored strictly in backend C memory.
 * Never backed by a GUC, never writable via SET or set_config().
 * Unconditionally cleared on XACT_EVENT_COMMIT / ABORT via RegisterXactCallback,
 * and accurately saved/restored across SAVEPOINT / ROLLBACK TO SAVEPOINT.
 */
static bool g_delegate_principal_set = false;
static char g_delegate_principal[AMBIT_MAX_PRINCIPAL_LEN] = {0};

/* Internal re-entrancy guards & active action stack (also reset at xact end) */
#define AMBIT_ACTION_STACK_MAX        16
#define AMBIT_MAX_ALLOWED_GRANT_ROLES 32
#define AMBIT_MAX_CREATED_PER_ACTION  64

typedef struct AmbitActionFrame
{
    char action_key[AMBIT_MAX_ACTION_LEN];
    char resource_id[AMBIT_MAX_PRINCIPAL_LEN];
    char required_permission[AMBIT_MAX_PRINCIPAL_LEN];
    bool allow_catalog_ops;
    int  n_allowed_grant_roles;
    char allowed_grant_roles[AMBIT_MAX_ALLOWED_GRANT_ROLES][AMBIT_MAX_PRINCIPAL_LEN];
    int  n_created_resources;
    char created_resources[AMBIT_MAX_CREATED_PER_ACTION][AMBIT_MAX_PRINCIPAL_LEN];
} AmbitActionFrame;

static AmbitActionFrame g_action_stack[AMBIT_ACTION_STACK_MAX];
static int              g_action_depth = 0;

/* Subtransaction savepoint stack for delegate principal & action depth */
typedef struct AmbitPrincipalSubxact
{
    SubTransactionId              subid;
    bool                          principal_set;
    char                          principal[AMBIT_MAX_PRINCIPAL_LEN];
    int                           action_depth;
    struct AmbitPrincipalSubxact *prev;
} AmbitPrincipalSubxact;

static AmbitPrincipalSubxact *g_principal_subxact_stack = NULL;

static bool g_refreshing_keys = false;
static bool g_in_index_sync = false;
static bool g_in_tree_maintenance = false;
static char g_reparenting_res_id[AMBIT_MAX_PRINCIPAL_LEN] = {0};

/* Per-command role cache (cleared on every transaction end and command change) */
static Oid           g_cached_role_oid = InvalidOid;
static TransactionId g_cached_role_xid = InvalidTransactionId;
static CommandId     g_cached_role_cid = InvalidCommandId;
static AmbitRoleInfo g_cached_role_info;
static bool          g_cached_role_valid = false;

PG_FUNCTION_INFO_V1(ambit_set_principal);
PG_FUNCTION_INFO_V1(ambit_current_principal);
PG_FUNCTION_INFO_V1(ambit_is_owner);
PG_FUNCTION_INFO_V1(ambit_is_refreshing_keys_sql);
PG_FUNCTION_INFO_V1(ambit_set_refreshing_keys_sql);
PG_FUNCTION_INFO_V1(ambit_is_in_index_sync_sql);
PG_FUNCTION_INFO_V1(ambit_set_in_index_sync_sql);
PG_FUNCTION_INFO_V1(ambit_require_admin_sql);
PG_FUNCTION_INFO_V1(ambit_invalidate_caches_sql);

bool
ambit_extension_installed(void)
{
    Oid nsp = get_namespace_oid("ambit", true);

    if (!OidIsValid(nsp))
        return false;

    return OidIsValid(get_relname_relid("db_roles", nsp));
}

void
ambit_sys_enter(AmbitSysCtx *ctx)
{
    GetUserIdAndSecContext(&ctx->userid, &ctx->sec_context);
    SetUserIdAndSecContext(BOOTSTRAP_SUPERUSERID,
                           ctx->sec_context |
                           SECURITY_LOCAL_USERID_CHANGE |
                           SECURITY_RESTRICTED_OPERATION);
    ctx->nestlevel = NewGUCNestLevel();
    RestrictSearchPath();
}

void
ambit_sys_exit(const AmbitSysCtx *ctx)
{
    AtEOXact_GUC(true, ctx->nestlevel);
    SetUserIdAndSecContext(ctx->userid, ctx->sec_context);
}

void
ambit_principal_xact_reset(void)
{
    g_delegate_principal_set = false;
    g_delegate_principal[0] = '\0';
    g_action_depth = 0;
    g_principal_subxact_stack = NULL;
    g_refreshing_keys = false;
    g_in_index_sync = false;
    g_in_tree_maintenance = false;
    g_reparenting_res_id[0] = '\0';
    g_cached_role_valid = false;
}

bool
ambit_has_delegate_principal(void)
{
    return g_delegate_principal_set;
}

void
ambit_principal_subxact_callback(SubXactEvent event,
                                 SubTransactionId mySubid,
                                 SubTransactionId parentSubid)
{
    if (event == SUBXACT_EVENT_START_SUB)
    {
        AmbitPrincipalSubxact *entry;

        if (TopTransactionContext == NULL)
            return;

        entry = (AmbitPrincipalSubxact *) MemoryContextAllocZero(
            TopTransactionContext, sizeof(AmbitPrincipalSubxact));
        entry->subid = mySubid;
        entry->principal_set = g_delegate_principal_set;
        strlcpy(entry->principal, g_delegate_principal, sizeof(entry->principal));
        entry->action_depth = g_action_depth;
        entry->prev = g_principal_subxact_stack;
        g_principal_subxact_stack = entry;
    }
    else if (event == SUBXACT_EVENT_COMMIT_SUB)
    {
        while (g_principal_subxact_stack != NULL)
        {
            AmbitPrincipalSubxact *top = g_principal_subxact_stack;
            bool match = (top->subid == mySubid);
            g_principal_subxact_stack = top->prev;
            if (match)
                break;
        }
    }
    else if (event == SUBXACT_EVENT_ABORT_SUB)
    {
        bool restored = false;

        while (g_principal_subxact_stack != NULL)
        {
            AmbitPrincipalSubxact *top = g_principal_subxact_stack;
            bool match = (top->subid == mySubid);

            g_delegate_principal_set = top->principal_set;
            strlcpy(g_delegate_principal, top->principal, sizeof(g_delegate_principal));
            g_action_depth = top->action_depth;
            g_principal_subxact_stack = top->prev;
            restored = true;
            if (match)
                break;
        }

        if (restored)
        {
            ambit_intervals_xact_reset();
            ambit_policy_xact_reset();
            ambit_gist_xact_reset();
            ambit_planner_xact_reset();
        }

        g_refreshing_keys = false;
        g_in_index_sync = false;
        g_cached_role_valid = false;
    }
}

const char *
ambit_get_active_action(void)
{
    if (g_action_depth <= 0)
        return NULL;
    return g_action_stack[g_action_depth - 1].action_key;
}

const char *
ambit_get_active_action_resource(void)
{
    if (g_action_depth <= 0)
        return NULL;
    return g_action_stack[g_action_depth - 1].resource_id;
}

const char *
ambit_get_active_action_required_permission(void)
{
    if (g_action_depth <= 0)
        return NULL;
    return g_action_stack[g_action_depth - 1].required_permission;
}

bool
ambit_active_action_allows_catalog_ops(void)
{
    if (g_action_depth <= 0)
        return false;
    return g_action_stack[g_action_depth - 1].allow_catalog_ops;
}

static bool
ambit_is_reserved_system_role(const char *role_key)
{
    if (role_key == NULL || role_key[0] == '\0')
        return true;
    if (strncmp(role_key, "__", 2) == 0)
        return true;
    if (strncmp(role_key, "ambit:", 6) == 0 || strncmp(role_key, "ambit_sys", 9) == 0)
        return true;
    return false;
}

bool
ambit_active_action_allows_grant_role(const char *role_key)
{
    const AmbitActionFrame *f;
    int                     i;

    if (g_action_depth <= 0 || role_key == NULL || role_key[0] == '\0')
        return false;

    f = &g_action_stack[g_action_depth - 1];
    for (i = 0; i < f->n_allowed_grant_roles; i++)
    {
        if (strcmp(f->allowed_grant_roles[i], "*") == 0)
        {
            if (f->allow_catalog_ops && !ambit_is_reserved_system_role(role_key))
                return true;
            continue;
        }
        if (strcmp(f->allowed_grant_roles[i], role_key) == 0)
            return true;
    }
    return false;
}

bool
ambit_active_action_explicitly_allows_grant_role(const char *role_key)
{
    const AmbitActionFrame *f;
    int                     i;

    if (g_action_depth <= 0 || role_key == NULL || role_key[0] == '\0')
        return false;

    if (ambit_is_reserved_system_role(role_key))
        return false;

    f = &g_action_stack[g_action_depth - 1];
    for (i = 0; i < f->n_allowed_grant_roles; i++)
    {
        if (strcmp(f->allowed_grant_roles[i], role_key) == 0)
            return true;
    }
    return false;
}

bool
ambit_active_action_created_resource(const char *resource_id)
{
    const AmbitActionFrame *f;
    int                     i;

    if (g_action_depth <= 0 || resource_id == NULL || resource_id[0] == '\0')
        return false;

    f = &g_action_stack[g_action_depth - 1];
    for (i = 0; i < f->n_created_resources; i++)
    {
        if (strcmp(f->created_resources[i], resource_id) == 0)
            return true;
    }
    return false;
}

void
ambit_active_action_record_created_resource(const char *resource_id)
{
    AmbitActionFrame *f;
    int               i;

    if (g_action_depth <= 0 || resource_id == NULL || resource_id[0] == '\0')
        return;

    f = &g_action_stack[g_action_depth - 1];
    for (i = 0; i < f->n_created_resources; i++)
    {
        if (strcmp(f->created_resources[i], resource_id) == 0)
            return;
    }

    if (f->n_created_resources >= AMBIT_MAX_CREATED_PER_ACTION)
        ereport(ERROR,
                (errcode(ERRCODE_PROGRAM_LIMIT_EXCEEDED),
                 errmsg("ambit: maximum resources created per action (%d) exceeded",
                        AMBIT_MAX_CREATED_PER_ACTION)));

    strlcpy(f->created_resources[f->n_created_resources],
            resource_id,
            sizeof(f->created_resources[0]));
    f->n_created_resources++;
}

void
ambit_push_action(const char *action_key,
                  const char *resource_id,
                  const char *required_permission,
                  bool allow_catalog_ops,
                  char **allowed_grant_roles,
                  int n_allowed_grant_roles)
{
    AmbitActionFrame *f;
    int               i;
    int               cnt;

    if (g_action_depth >= AMBIT_ACTION_STACK_MAX)
        ereport(ERROR,
                (errcode(ERRCODE_PROGRAM_LIMIT_EXCEEDED),
                 errmsg("ambit: action nesting depth exceeded")));

    f = &g_action_stack[g_action_depth];
    memset(f, 0, sizeof(*f));
    strlcpy(f->action_key, action_key ? action_key : "", sizeof(f->action_key));
    strlcpy(f->resource_id, resource_id ? resource_id : "", sizeof(f->resource_id));
    strlcpy(f->required_permission, required_permission ? required_permission : "", sizeof(f->required_permission));
    f->allow_catalog_ops = allow_catalog_ops;

    cnt = (n_allowed_grant_roles > AMBIT_MAX_ALLOWED_GRANT_ROLES)
              ? AMBIT_MAX_ALLOWED_GRANT_ROLES
              : n_allowed_grant_roles;
    if (cnt < 0)
        cnt = 0;

    f->n_allowed_grant_roles = 0;
    for (i = 0; i < cnt; i++)
    {
        if (allowed_grant_roles != NULL && allowed_grant_roles[i] != NULL &&
            allowed_grant_roles[i][0] != '\0')
        {
            strlcpy(f->allowed_grant_roles[f->n_allowed_grant_roles],
                    allowed_grant_roles[i],
                    sizeof(f->allowed_grant_roles[0]));
            f->n_allowed_grant_roles++;
        }
    }

    g_action_depth++;
}

void
ambit_pop_action(void)
{
    if (g_action_depth > 0)
        g_action_depth--;
}

bool
ambit_is_refreshing_keys(void)
{
    return g_refreshing_keys;
}

void
ambit_set_refreshing_keys(bool val)
{
    g_refreshing_keys = val;
}

bool
ambit_is_in_index_sync(void)
{
    return g_in_index_sync;
}

void
ambit_set_in_index_sync(bool val)
{
    g_in_index_sync = val;
}

bool
ambit_is_in_tree_maintenance(void)
{
    return g_in_tree_maintenance;
}

void
ambit_set_in_tree_maintenance(bool val)
{
    g_in_tree_maintenance = val;
}

const char *
ambit_get_reparenting_res_id(void)
{
    return (g_reparenting_res_id[0] != '\0') ? g_reparenting_res_id : NULL;
}

void
ambit_set_reparenting_res_id(const char *res_id)
{
    if (res_id != NULL && res_id[0] != '\0')
        strlcpy(g_reparenting_res_id, res_id, sizeof(g_reparenting_res_id));
    else
        g_reparenting_res_id[0] = '\0';
}

void
ambit_lookup_role_by_oid(Oid role_oid, AmbitRoleInfo *info)
{
    TransactionId cur_xid = GetTopTransactionIdIfAny();
    CommandId     cur_cid = GetCurrentCommandId(false);
    char         *role_name;
    AmbitSysCtx   sys_ctx;
    int           ret;
    Oid           argtypes[1] = {TEXTOID};
    Datum         argvals[1];
    char          argnulls[1] = {' '};

    if (g_cached_role_valid &&
        g_cached_role_oid == role_oid &&
        g_cached_role_xid == cur_xid &&
        g_cached_role_cid == cur_cid)
    {
        *info = g_cached_role_info;
        return;
    }

    memset(info, 0, sizeof(*info));
    info->mode = AMBIT_ROLE_UNREGISTERED;

    role_name = GetUserNameFromId(role_oid, false);

    ambit_sys_enter(&sys_ctx);
    PG_TRY();
    {
        Oid  ambit_nsp = get_namespace_oid("ambit", true);
        Oid  dr_relid = OidIsValid(ambit_nsp) ? get_relname_relid("db_roles", ambit_nsp) : InvalidOid;
        bool has_ro_col = (OidIsValid(dr_relid) && get_attnum(dr_relid, "read_only") != InvalidAttrNumber);

        if (SPI_connect() != SPI_OK_CONNECT)
            elog(ERROR, "ambit: SPI_connect failed in role lookup");

        argvals[0] = CStringGetTextDatum(role_name);

        if (has_ro_col)
        {
            ret = SPI_execute_with_args(
                "SELECT mode, principal_id, allowed_scope_resource_id, read_only "
                "FROM ambit.db_roles WHERE pg_role = $1",
                1, argtypes, argvals, argnulls, true, 1);
        }
        else
        {
            ret = SPI_execute_with_args(
                "SELECT mode, principal_id, allowed_scope_resource_id "
                "FROM ambit.db_roles WHERE pg_role = $1",
                1, argtypes, argvals, argnulls, true, 1);
        }

        if (ret != SPI_OK_SELECT)
            elog(ERROR, "ambit: failed to query ambit.db_roles");

        if (SPI_processed == 1)
        {
            HeapTuple tup = SPI_tuptable->vals[0];
            TupleDesc tupdesc = SPI_tuptable->tupdesc;
            bool      isnull;
            Datum     d;
            char     *mode_str;

            d = SPI_getbinval(tup, tupdesc, 1, &isnull);
            if (!isnull)
            {
                mode_str = TextDatumGetCString(d);
                if (strcmp(mode_str, "admin") == 0)
                    info->mode = AMBIT_ROLE_ADMIN;
                else if (strcmp(mode_str, "direct") == 0)
                    info->mode = AMBIT_ROLE_DIRECT;
                else if (strcmp(mode_str, "delegate") == 0)
                    info->mode = AMBIT_ROLE_DELEGATE;
                pfree(mode_str);
            }

            d = SPI_getbinval(tup, tupdesc, 2, &isnull);
            if (!isnull)
            {
                char *pid = TextDatumGetCString(d);
                strlcpy(info->principal_id, pid, sizeof(info->principal_id));
                info->has_principal_id = true;
                pfree(pid);
            }

            d = SPI_getbinval(tup, tupdesc, 3, &isnull);
            if (!isnull)
            {
                char *sc = TextDatumGetCString(d);
                strlcpy(info->allowed_scope, sc, sizeof(info->allowed_scope));
                info->has_allowed_scope = true;
                pfree(sc);
            }

            if (has_ro_col)
            {
                d = SPI_getbinval(tup, tupdesc, 4, &isnull);
                info->read_only = (!isnull && DatumGetBool(d));
            }
        }
        else if (superuser_arg(role_oid) ||
                 (OidIsValid(MyDatabaseId) &&
                  object_ownercheck(DatabaseRelationId, MyDatabaseId, role_oid)))
        {
            info->mode = AMBIT_ROLE_ADMIN;
        }

        SPI_finish();
    }
    PG_FINALLY();
    {
        ambit_sys_exit(&sys_ctx);
    }
    PG_END_TRY();

    g_cached_role_oid = role_oid;
    g_cached_role_xid = cur_xid;
    g_cached_role_cid = cur_cid;
    g_cached_role_info = *info;
    g_cached_role_valid = true;
}

void
ambit_check_no_role_switch(void)
{
    Oid sess_uid = GetSessionUserId();
    Oid outer_uid = GetOuterUserId();

    if (!superuser_arg(sess_uid) && outer_uid != sess_uid)
    {
        AmbitRoleInfo sess_role;

        if (!ambit_extension_installed())
            return;

        ambit_lookup_role_by_oid(sess_uid, &sess_role);
        if (sess_role.mode != AMBIT_ROLE_ADMIN)
        {
            ereport(ERROR,
                    (errcode(ERRCODE_INSUFFICIENT_PRIVILEGE),
                     errmsg("ambit: role switching is not allowed for non-admin sessions")));
        }
    }
}

void
ambit_lookup_current_role(AmbitRoleInfo *info)
{
    ambit_check_no_role_switch();
    ambit_lookup_role_by_oid(GetOuterUserId(), info);
}

void
ambit_require_admin(const char *func_name)
{
    AmbitRoleInfo role;

    ambit_check_no_role_switch();

    if (superuser())
        return;

    ambit_lookup_role_by_oid(GetUserId(), &role);
    if (role.mode == AMBIT_ROLE_ADMIN)
        return;

    ereport(ERROR,
            (errcode(ERRCODE_INSUFFICIENT_PRIVILEGE),
             errmsg("ambit: %s() requires admin privileges", func_name)));
}

bool
ambit_resolve_principal(char *out_buf, size_t out_len,
                        bool *out_is_admin,
                        char *out_scope_buf, size_t out_scope_len,
                        bool *out_has_scope,
                        bool raise_on_error)
{
    AmbitRoleInfo role;

    if (out_is_admin)
        *out_is_admin = false;
    if (out_has_scope)
        *out_has_scope = false;
    if (out_scope_buf && out_scope_len > 0)
        out_scope_buf[0] = '\0';

    ambit_lookup_current_role(&role);

    if (role.has_allowed_scope && out_scope_buf && out_scope_len > 0)
    {
        strlcpy(out_scope_buf, role.allowed_scope, out_scope_len);
        if (out_has_scope)
            *out_has_scope = true;
    }

    switch (role.mode)
    {
        case AMBIT_ROLE_ADMIN:
            if (g_delegate_principal_set)
            {
                strlcpy(out_buf, g_delegate_principal, out_len);
                if (out_is_admin)
                    *out_is_admin = false;
            }
            else
            {
                strlcpy(out_buf, "__admin__", out_len);
                if (out_is_admin)
                    *out_is_admin = true;
            }
            return true;

        case AMBIT_ROLE_DIRECT:
            if (!role.has_principal_id || role.principal_id[0] == '\0')
            {
                if (raise_on_error)
                    ereport(ERROR,
                            (errcode(ERRCODE_INSUFFICIENT_PRIVILEGE),
                             errmsg("ambit: direct role is missing principal_id in ambit.db_roles")));
                return false;
            }
            strlcpy(out_buf, role.principal_id, out_len);
            return true;

        case AMBIT_ROLE_DELEGATE:
            if (!g_delegate_principal_set)
            {
                if (raise_on_error)
                    ereport(ERROR,
                            (errcode(ERRCODE_INSUFFICIENT_PRIVILEGE),
                             errmsg("ambit: delegate role must call ambit.set_principal() inside a transaction before querying protected tables")));
                return false;
            }
            strlcpy(out_buf, g_delegate_principal, out_len);
            return true;

        case AMBIT_ROLE_UNREGISTERED:
        default:
            if (raise_on_error)
                ereport(ERROR,
                        (errcode(ERRCODE_INSUFFICIENT_PRIVILEGE),
                         errmsg("ambit: role \"%s\" is not registered in ambit.db_roles",
                                GetUserNameFromId(GetOuterUserId(), false))));
            return false;
    }
}

Datum
ambit_set_principal(PG_FUNCTION_ARGS)
{
    AmbitRoleInfo role;
    text         *pid_text;
    char         *pid_str;

    if (PG_ARGISNULL(0))
        ereport(ERROR,
                (errcode(ERRCODE_INVALID_PARAMETER_VALUE),
                 errmsg("ambit.set_principal(): principal_id cannot be NULL")));

    ambit_lookup_current_role(&role);

    if (role.mode != AMBIT_ROLE_DELEGATE && role.mode != AMBIT_ROLE_ADMIN)
    {
        ereport(ERROR,
                (errcode(ERRCODE_INSUFFICIENT_PRIVILEGE),
                 errmsg("ambit.set_principal(): only delegate or admin roles may call set_principal()")));
    }

    if (!IsTransactionBlock())
    {
        ereport(ERROR,
                (errcode(ERRCODE_INSUFFICIENT_PRIVILEGE),
                 errmsg("ambit.set_principal() must be called inside an explicit transaction block (BEGIN ... COMMIT)")));
    }

    pid_text = PG_GETARG_TEXT_PP(0);
    pid_str = text_to_cstring(pid_text);

    if (pid_str[0] == '\0' || strlen(pid_str) >= AMBIT_MAX_PRINCIPAL_LEN)
    {
        pfree(pid_str);
        ereport(ERROR,
                (errcode(ERRCODE_INVALID_PARAMETER_VALUE),
                 errmsg("ambit.set_principal(): invalid principal_id length")));
    }

    strlcpy(g_delegate_principal, pid_str, sizeof(g_delegate_principal));
    g_delegate_principal_set = true;

    /* Invalidate auth interval & policy caches since active principal changed */
    ambit_intervals_xact_reset();
    ambit_policy_xact_reset();

    pfree(pid_str);
    PG_RETURN_VOID();
}

Datum
ambit_current_principal(PG_FUNCTION_ARGS)
{
    char buf[AMBIT_MAX_PRINCIPAL_LEN];
    bool is_admin = false;

    ambit_resolve_principal(buf, sizeof(buf), &is_admin, NULL, 0, NULL, true);
    PG_RETURN_TEXT_P(cstring_to_text(buf));
}

Datum
ambit_is_owner(PG_FUNCTION_ARGS)
{
    char  principal[AMBIT_MAX_PRINCIPAL_LEN];
    bool  is_admin = false;
    char *owner_id;
    bool  match;

    /* Always validate caller role/principal even when owner arg is NULL (fail closed!) */
    ambit_resolve_principal(principal, sizeof(principal), &is_admin, NULL, 0, NULL, true);

    if (is_admin)
        PG_RETURN_BOOL(true);

    if (PG_ARGISNULL(0))
        PG_RETURN_BOOL(false);

    owner_id = text_to_cstring(PG_GETARG_TEXT_PP(0));
    match = (strcmp(principal, owner_id) == 0);
    pfree(owner_id);
    PG_RETURN_BOOL(match);
}

Datum
ambit_is_refreshing_keys_sql(PG_FUNCTION_ARGS)
{
    PG_RETURN_BOOL(g_refreshing_keys);
}

Datum
ambit_set_refreshing_keys_sql(PG_FUNCTION_ARGS)
{
    ambit_require_admin("ambit_sys.set_refreshing_keys");
    g_refreshing_keys = (!PG_ARGISNULL(0) && PG_GETARG_BOOL(0));
    PG_RETURN_VOID();
}

Datum
ambit_is_in_index_sync_sql(PG_FUNCTION_ARGS)
{
    PG_RETURN_BOOL(g_in_index_sync);
}

Datum
ambit_set_in_index_sync_sql(PG_FUNCTION_ARGS)
{
    ambit_require_admin("ambit_sys.set_in_index_sync");
    g_in_index_sync = (!PG_ARGISNULL(0) && PG_GETARG_BOOL(0));
    PG_RETURN_VOID();
}

Datum
ambit_require_admin_sql(PG_FUNCTION_ARGS)
{
    char *fn = PG_ARGISNULL(0) ? pstrdup("ambit") : text_to_cstring(PG_GETARG_TEXT_PP(0));
    ambit_require_admin(fn);
    pfree(fn);
    PG_RETURN_VOID();
}

Datum
ambit_invalidate_caches_sql(PG_FUNCTION_ARGS)
{
    ambit_require_admin("ambit_sys.invalidate_caches");
    ambit_intervals_xact_reset();
    ambit_policy_xact_reset();
    ambit_gist_xact_reset();
    ambit_planner_xact_reset();
    g_cached_role_valid = false;
    PG_RETURN_VOID();
}
