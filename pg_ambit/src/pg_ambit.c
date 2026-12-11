/*
 * Copyright (c) 2026 Genius Technology, Inc.
 * SPDX-License-Identifier: AGPL-3.0-only OR LicenseRef-AmbitDB-Commercial
 */
#include "ambit.h"

#include <limits.h>
#include "executor/executor.h"
#include "nodes/bitmapset.h"
#include "nodes/parsenodes.h"
#include "storage/proc.h"
#include "tcop/utility.h"
#include "utils/acl.h"
#include "utils/guc.h"
#include "utils/timeout.h"

PG_MODULE_MAGIC;

void _PG_init(void);

/* Configurable PGC_SUSET resource limits & ablation mode */
int  ambit_max_statement_timeout_ms = 30000;
int  ambit_max_work_mem_kb = 65536;
bool ambit_enforce_limits = true;
int  ambit_gist_prune_mode = AMBIT_PRUNE_FULL;

static const struct config_enum_entry ambit_gist_prune_mode_options[] = {
    {"full", AMBIT_PRUNE_FULL, false},
    {"euler_only", AMBIT_PRUNE_EULER_ONLY, false},
    {"sort_only", AMBIT_PRUNE_SORT_ONLY, false},
    {NULL, 0, false}
};

static ProcessUtility_hook_type prev_ProcessUtility = NULL;
static ExecutorStart_hook_type  prev_ExecutorStart  = NULL;
static ExecutorEnd_hook_type    prev_ExecutorEnd    = NULL;

/* Track updatedCols & limit overrides from ExecutorStart -> ExecutorEnd */
static AmbitUpdateFrame g_update_stack[AMBIT_UPDATE_STACK_MAX];
static int              g_update_stack_depth = 0;

typedef struct AmbitExecFrame
{
    int  pushed;
    bool armed_timeout;
    bool clamped_work_mem;
    int  saved_work_mem;
    int  pending_del_base;
} AmbitExecFrame;

static AmbitExecFrame g_exec_frames[AMBIT_UPDATE_STACK_MAX];
static int            g_exec_depth = 0;

/* Subtransaction savepoint stack for update/exec depths */
typedef struct AmbitExecSubxact
{
    SubTransactionId         subid;
    int                      update_depth;
    int                      exec_depth;
    int                      pending_del_count;
    struct AmbitExecSubxact *prev;
} AmbitExecSubxact;

static AmbitExecSubxact *g_exec_subxact_stack = NULL;

void
ambit_push_update_frame(Oid relid, const Bitmapset *updated_cols)
{
    AmbitUpdateFrame *f;
    int               x;

    if (g_update_stack_depth >= AMBIT_UPDATE_STACK_MAX)
        return;

    f = &g_update_stack[g_update_stack_depth++];
    f->relid = relid;
    memset(f->col_mask, 0, sizeof(f->col_mask));

    x = -1;
    while ((x = bms_next_member(updated_cols, x)) >= 0)
    {
        AttrNumber attnum = (AttrNumber) (x + FirstLowInvalidHeapAttributeNumber);

        if (attnum > 0 && attnum < AMBIT_COLMASK_WORDS * 64)
        {
            f->col_mask[attnum >> 6] |= (UINT64_C(1) << (attnum & 63));
        }
    }
}

void
ambit_pop_update_frame(void)
{
    if (g_update_stack_depth > 0)
        g_update_stack_depth--;
}

bool
ambit_is_col_in_update_set(Oid relid, AttrNumber attnum)
{
    int i;

    if (attnum <= 0 || attnum >= AMBIT_COLMASK_WORDS * 64)
        return false;

    for (i = g_update_stack_depth - 1; i >= 0; i--)
    {
        if (g_update_stack[i].relid == relid)
        {
            return (g_update_stack[i].col_mask[attnum >> 6] &
                    (UINT64_C(1) << (attnum & 63))) != 0;
        }
    }
    return false;
}

void
ambit_reset_update_stack(void)
{
    g_update_stack_depth = 0;
    g_exec_depth = 0;
    g_exec_subxact_stack = NULL;
    ambit_truncate_pending_deletes(0);
}

static void
ambit_xact_callback(XactEvent event, void *arg)
{
    switch (event)
    {
        case XACT_EVENT_COMMIT:
        case XACT_EVENT_ABORT:
        case XACT_EVENT_PARALLEL_COMMIT:
        case XACT_EVENT_PARALLEL_ABORT:
            ambit_principal_xact_reset();
            ambit_intervals_xact_reset();
            ambit_policy_xact_reset();
            ambit_gist_xact_reset();
            ambit_planner_xact_reset();
            ambit_reset_update_stack();
            break;
        default:
            break;
    }
}

static void
ambit_subxact_callback(SubXactEvent event, SubTransactionId mySubid,
                       SubTransactionId parentSubid, void *arg)
{
    ambit_principal_subxact_callback(event, mySubid, parentSubid);

    if (event == SUBXACT_EVENT_START_SUB)
    {
        AmbitExecSubxact *entry;

        if (TopTransactionContext == NULL)
            return;

        entry = (AmbitExecSubxact *) MemoryContextAllocZero(
            TopTransactionContext, sizeof(AmbitExecSubxact));
        entry->subid = mySubid;
        entry->update_depth = g_update_stack_depth;
        entry->exec_depth = g_exec_depth;
        entry->pending_del_count = ambit_get_pending_delete_count();
        entry->prev = g_exec_subxact_stack;
        g_exec_subxact_stack = entry;
    }
    else if (event == SUBXACT_EVENT_COMMIT_SUB)
    {
        while (g_exec_subxact_stack != NULL)
        {
            AmbitExecSubxact *top = g_exec_subxact_stack;
            bool match = (top->subid == mySubid);
            g_exec_subxact_stack = top->prev;
            if (match)
                break;
        }
    }
    else if (event == SUBXACT_EVENT_ABORT_SUB)
    {
        bool restored = false;

        while (g_exec_subxact_stack != NULL)
        {
            AmbitExecSubxact *top = g_exec_subxact_stack;
            bool match = (top->subid == mySubid);

            g_update_stack_depth = top->update_depth;
            g_exec_depth = top->exec_depth;
            ambit_truncate_pending_deletes(top->pending_del_count);
            g_exec_subxact_stack = top->prev;
            restored = true;
            if (match)
                break;
        }

        if (!restored)
            ambit_reset_update_stack();
    }
}

/*
 * Tiny allowlist of safe client/formatting GUCs for non-admin SET statements.
 * Security-sensitive GUCs (search_path, role, session_authorization,
 * statement_timeout, idle_in_transaction_session_timeout,
 * work_mem, temp_file_limit, row_security, ambit.*) are strictly excluded.
 * Delegate roles may additionally set transaction-local finite lock_timeout
 * (SET LOCAL lock_timeout = '<N>ms' with 0 < N <= ambit_max_statement_timeout_ms)
 * for advisory-lock acquisition patterns used by standard frameworks.
 */
static bool
ambit_is_allowed_set_guc(const char *name)
{
    static const char *const allowed_gucs[] = {
        "TimeZone",
        "DateStyle",
        "IntervalStyle",
        "client_encoding",
        "client_min_messages",
        "extra_float_digits",
        "application_name",
        "standard_conforming_strings",
        "bytea_output",
        "transaction_isolation",
        "transaction_read_only",
        "transaction_deferrable",
        "lc_messages",
        "lc_monetary",
        "lc_numeric",
        "lc_time",
        NULL
    };
    int i;

    if (name == NULL)
        return false;

    for (i = 0; allowed_gucs[i] != NULL; i++)
    {
        if (pg_strcasecmp(name, allowed_gucs[i]) == 0)
            return true;
    }
    return false;
}

static bool
ambit_is_allowed_delegate_local_lock_timeout(VariableSetStmt *vstmt)
{
    A_Const *con;
    int      ms = 0;

    if (!vstmt->is_local || vstmt->kind != VAR_SET_VALUE)
        return false;
    if (vstmt->name == NULL || pg_strcasecmp(vstmt->name, "lock_timeout") != 0)
        return false;
    if (list_length(vstmt->args) != 1 || !IsA(linitial(vstmt->args), A_Const))
        return false;

    con = (A_Const *) linitial(vstmt->args);
    if (con->isnull)
        return false;

    if (IsA(&con->val, String))
    {
        if (!parse_int(strVal(&con->val), &ms, GUC_UNIT_MS, NULL))
            return false;
    }
    else if (IsA(&con->val, Integer))
    {
        ms = intVal(&con->val);
    }
    else
    {
        return false;
    }

    if (ms <= 0)
        return false;
    if (ambit_max_statement_timeout_ms > 0 && ms > ambit_max_statement_timeout_ms)
        return false;

    return true;
}

/*
 * Stock PostgREST v12 executes `SET LOCAL SCHEMA ''` (parsed as
 * `SET LOCAL search_path = ''`) while introspecting the schema cache.
 * An empty search_path is strictly MORE restrictive than default (blocks
 * unqualified public/pg_temp resolution), so allow it exclusively as a
 * transaction-local statement for delegate roles while continuing to block
 * every non-empty or session-level search_path modification.
 */
static bool
ambit_is_allowed_delegate_local_empty_search_path(VariableSetStmt *vstmt)
{
    A_Const *con;

    if (!vstmt->is_local || vstmt->kind != VAR_SET_VALUE)
        return false;
    if (vstmt->name == NULL || pg_strcasecmp(vstmt->name, "search_path") != 0)
        return false;
    if (list_length(vstmt->args) != 1 || !IsA(linitial(vstmt->args), A_Const))
        return false;

    con = (A_Const *) linitial(vstmt->args);
    if (con->isnull || !IsA(&con->val, String))
        return false;

    return (strVal(&con->val)[0] == '\0');
}

/*
 * Strict allowlist of utility statements permitted for non-admin roles
 * (direct, delegate, AND unregistered). Everything outside this allowlist
 * (DDL, DO, LOCK TABLE, DISCARD ALL, RESET ALL, COPY, TRUNCATE, LISTEN/NOTIFY,
 * VACUUM/ANALYZE/REINDEX/CLUSTER, GRANT/REVOKE, CALL, WITH HOLD cursors, etc.)
 * is rejected with ERRCODE_INSUFFICIENT_PRIVILEGE.
 */
static bool
ambit_is_allowed_utility_stmt(Node *parsetree, AmbitRoleMode role_mode)
{
    switch (nodeTag(parsetree))
    {
        case T_TransactionStmt:
        {
            TransactionStmt *tstmt = (TransactionStmt *) parsetree;
            switch (tstmt->kind)
            {
                case TRANS_STMT_BEGIN:
                case TRANS_STMT_START:
                case TRANS_STMT_COMMIT:
                case TRANS_STMT_ROLLBACK:
                case TRANS_STMT_SAVEPOINT:
                case TRANS_STMT_RELEASE:
                case TRANS_STMT_ROLLBACK_TO:
                    return true;
                default:
                    return false;
            }
        }

        case T_PrepareStmt:
        case T_ExecuteStmt:
        case T_DeallocateStmt:
        case T_FetchStmt:
        case T_ClosePortalStmt:
        case T_VariableShowStmt:
            return true;

        case T_ExplainStmt:
        {
            ExplainStmt *estmt = (ExplainStmt *) parsetree;
            if (estmt->query == NULL)
                return false;
            if (IsA(estmt->query, Query))
            {
                Query *q = (Query *) estmt->query;
                return (q->commandType == CMD_SELECT ||
                        q->commandType == CMD_INSERT ||
                        q->commandType == CMD_UPDATE ||
                        q->commandType == CMD_DELETE ||
                        q->commandType == CMD_MERGE);
            }
            return (IsA(estmt->query, SelectStmt) ||
                    IsA(estmt->query, InsertStmt) ||
                    IsA(estmt->query, UpdateStmt) ||
                    IsA(estmt->query, DeleteStmt) ||
                    IsA(estmt->query, MergeStmt));
        }

        case T_DeclareCursorStmt:
        {
            DeclareCursorStmt *dstmt = (DeclareCursorStmt *) parsetree;
            return ((dstmt->options & CURSOR_OPT_HOLD) == 0);
        }

        case T_VariableSetStmt:
        {
            VariableSetStmt *vstmt = (VariableSetStmt *) parsetree;

            /* Block RESET ALL unconditionally */
            if (vstmt->kind == VAR_RESET_ALL)
                return false;

            /* Allow SET TRANSACTION ISOLATION LEVEL / READ ONLY / DEFERRABLE */
            if (vstmt->kind == VAR_SET_MULTI)
            {
                return (vstmt->name != NULL &&
                        pg_strcasecmp(vstmt->name, "TRANSACTION") == 0);
            }

            /* Allow RESET ROLE only when session user is superuser (e.g. test harnesses) */
            if (vstmt->kind == VAR_RESET &&
                vstmt->name != NULL &&
                pg_strcasecmp(vstmt->name, "role") == 0 &&
                superuser_arg(GetSessionUserId()))
            {
                return true;
            }

            if (role_mode == AMBIT_ROLE_DELEGATE &&
                (ambit_is_allowed_delegate_local_lock_timeout(vstmt) ||
                 ambit_is_allowed_delegate_local_empty_search_path(vstmt)))
            {
                return true;
            }

            return ambit_is_allowed_set_guc(vstmt->name);
        }

        default:
            return false;
    }
}

static void
ambit_ProcessUtility(PlannedStmt *pstmt,
                     const char *queryString,
                     bool readOnlyTree,
                     ProcessUtilityContext context,
                     ParamListInfo params,
                     QueryEnvironment *queryEnv,
                     DestReceiver *dest,
                     QueryCompletion *qc)
{
    Node *parsetree = pstmt->utilityStmt;

    if (IsTransactionState() &&
        !superuser() &&
        ambit_extension_installed())
    {
        AmbitRoleInfo role;

        ambit_lookup_current_role(&role);

        if (role.mode != AMBIT_ROLE_ADMIN &&
            !ambit_is_allowed_utility_stmt(parsetree, role.mode))
        {
            const char *mode_label =
                (role.mode == AMBIT_ROLE_DIRECT)   ? "direct" :
                (role.mode == AMBIT_ROLE_DELEGATE) ? "delegate" :
                                                     "unregistered";

            ereport(ERROR,
                    (errcode(ERRCODE_INSUFFICIENT_PRIVILEGE),
                     errmsg("ambit: utility statement is prohibited for %s role",
                            mode_label)));
        }
    }

    if (prev_ProcessUtility)
        prev_ProcessUtility(pstmt, queryString, readOnlyTree, context,
                            params, queryEnv, dest, qc);
    else
        standard_ProcessUtility(pstmt, queryString, readOnlyTree, context,
                                params, queryEnv, dest, qc);
}

static void
ambit_ExecutorStart(QueryDesc *queryDesc, int eflags)
{
    int  pushed = 0;
    bool armed_timeout = false;
    bool clamped_work_mem = false;
    int  saved_work_mem = work_mem;

    if (IsTransactionState() &&
        !superuser() &&
        ambit_extension_installed())
    {
        AmbitRoleInfo role;

        ambit_lookup_current_role(&role);

        /*
         * Fail closed on ANY query touching a protected table when no principal is bound
         * (unauthenticated delegate, unregistered role, or misconfigured direct role).
         * This closes the 0-row existence oracle where Postgres RLS USING() is never
         * evaluated on empty tables. Zero overhead on authenticated queries!
         */
        if ((role.mode == AMBIT_ROLE_UNREGISTERED ||
             (role.mode == AMBIT_ROLE_DELEGATE && !ambit_has_delegate_principal()) ||
             (role.mode == AMBIT_ROLE_DIRECT && (!role.has_principal_id || role.principal_id[0] == '\0'))) &&
            queryDesc != NULL &&
            queryDesc->plannedstmt != NULL &&
            queryDesc->plannedstmt->permInfos != NIL)
        {
            ListCell *lc;

            foreach(lc, queryDesc->plannedstmt->permInfos)
            {
                RTEPermissionInfo *pi = lfirst_node(RTEPermissionInfo, lc);

                if (ambit_is_protected_table(pi->relid))
                {
                    char tmp_principal[AMBIT_MAX_PRINCIPAL_LEN];
                    ambit_resolve_principal(tmp_principal, sizeof(tmp_principal),
                                            NULL, NULL, 0, NULL, true);
                    break;
                }
            }
        }

        if (role.mode != AMBIT_ROLE_ADMIN && ambit_enforce_limits)
        {
            if (ambit_max_statement_timeout_ms > 0)
            {
                bool needs_cap = (StatementTimeout == 0 ||
                                  StatementTimeout > ambit_max_statement_timeout_ms);

                if (g_exec_depth == 0)
                {
                    if (needs_cap || !get_timeout_active(STATEMENT_TIMEOUT))
                    {
                        enable_timeout_after(STATEMENT_TIMEOUT,
                                             ambit_max_statement_timeout_ms);
                        armed_timeout = true;
                    }
                }
                else if (!get_timeout_active(STATEMENT_TIMEOUT))
                {
                    enable_timeout_after(STATEMENT_TIMEOUT,
                                         ambit_max_statement_timeout_ms);
                    armed_timeout = true;
                }
            }

            if (ambit_max_work_mem_kb > 0 && work_mem > ambit_max_work_mem_kb)
            {
                saved_work_mem = work_mem;
                work_mem = ambit_max_work_mem_kb;
                clamped_work_mem = true;
            }
        }
    }

    if (queryDesc != NULL &&
        queryDesc->plannedstmt != NULL &&
        queryDesc->plannedstmt->permInfos != NIL)
    {
        ListCell *lc;

        foreach(lc, queryDesc->plannedstmt->permInfos)
        {
            RTEPermissionInfo *pi = lfirst_node(RTEPermissionInfo, lc);

            if (!bms_is_empty(pi->updatedCols))
            {
                ambit_push_update_frame(pi->relid, pi->updatedCols);
                pushed++;
            }
        }
    }

    if (g_exec_depth < AMBIT_UPDATE_STACK_MAX)
    {
        AmbitExecFrame *ef = &g_exec_frames[g_exec_depth++];
        ef->pushed = pushed;
        ef->armed_timeout = armed_timeout;
        ef->clamped_work_mem = clamped_work_mem;
        ef->saved_work_mem = saved_work_mem;
        ef->pending_del_base = ambit_get_pending_delete_count();
    }

    if (prev_ExecutorStart)
        prev_ExecutorStart(queryDesc, eflags);
    else
        standard_ExecutorStart(queryDesc, eflags);
}

static void
ambit_ExecutorEnd(QueryDesc *queryDesc)
{
    if (prev_ExecutorEnd)
        prev_ExecutorEnd(queryDesc);
    else
        standard_ExecutorEnd(queryDesc);

    if (g_exec_depth > 0)
    {
        AmbitExecFrame ef = g_exec_frames[--g_exec_depth];

        while (ef.pushed-- > 0)
            ambit_pop_update_frame();

        if (ef.clamped_work_mem)
            work_mem = ef.saved_work_mem;

        if (ef.armed_timeout && g_exec_depth == 0)
            disable_timeout(STATEMENT_TIMEOUT, false);

        if (ambit_get_pending_delete_count() > ef.pending_del_base &&
            IsTransactionState() &&
            ambit_extension_installed())
        {
            ambit_flush_pending_resource_deletes(ef.pending_del_base);
        }
    }

    /* Catch SELECT set_config('role', ...) immediately on the statement that ran it */
    if (IsTransactionState() &&
        !superuser() &&
        ambit_extension_installed())
    {
        ambit_check_no_role_switch();
    }
}

void
_PG_init(void)
{
    DefineCustomIntVariable(
        "ambit.max_statement_timeout_ms",
        "Maximum statement_timeout enforced for non-admin AmbitDB sessions (0 disables).",
        NULL,
        &ambit_max_statement_timeout_ms,
        30000,
        0,
        INT_MAX,
        PGC_SUSET,
        GUC_UNIT_MS,
        NULL,
        NULL,
        NULL);

    DefineCustomIntVariable(
        "ambit.max_work_mem_kb",
        "Maximum work_mem (in KB) enforced for non-admin AmbitDB sessions (0 disables).",
        NULL,
        &ambit_max_work_mem_kb,
        65536,
        0,
        INT_MAX,
        PGC_SUSET,
        GUC_UNIT_KB,
        NULL,
        NULL,
        NULL);

    DefineCustomBoolVariable(
        "ambit.enforce_limits",
        "Enforce resource limits (statement_timeout and work_mem caps) on non-admin sessions.",
        NULL,
        &ambit_enforce_limits,
        true,
        PGC_SUSET,
        0,
        NULL,
        NULL,
        NULL);

    DefineCustomEnumVariable(
        "ambit.gist_prune_mode",
        "GiST internal-node pruning mode for benchmarking/ablation (full, euler_only, sort_only).",
        NULL,
        &ambit_gist_prune_mode,
        AMBIT_PRUNE_FULL,
        ambit_gist_prune_mode_options,
        PGC_SUSET,
        0,
        NULL,
        NULL,
        NULL);

    RegisterXactCallback(ambit_xact_callback, NULL);
    RegisterSubXactCallback(ambit_subxact_callback, NULL);

    prev_ProcessUtility = ProcessUtility_hook;
    ProcessUtility_hook = ambit_ProcessUtility;

    prev_ExecutorStart = ExecutorStart_hook;
    ExecutorStart_hook = ambit_ExecutorStart;

    prev_ExecutorEnd = ExecutorEnd_hook;
    ExecutorEnd_hook = ambit_ExecutorEnd;

    ambit_planner_init();
}
