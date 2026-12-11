/*
 * Copyright (c) 2026 Genius Technology, Inc.
 * SPDX-License-Identifier: AGPL-3.0-only OR LicenseRef-AmbitDB-Commercial
 */
#ifndef AMBIT_H
#define AMBIT_H

#include "postgres.h"
#include "fmgr.h"
#include "access/gist.h"
#include "access/xact.h"
#include "catalog/namespace.h"
#include "executor/spi.h"
#include "miscadmin.h"
#include "utils/builtins.h"
#include "utils/memutils.h"
#include "utils/snapmgr.h"
#include "utils/timestamp.h"

/* Maximum 64-bit Euler interval coordinate: 2^62 */
#define AMBIT_MAX_TIN            (INT64_C(1) << 62)
#define AMBIT_MAX_PRINCIPAL_LEN  256
#define AMBIT_MAX_ACTION_LEN     128
#define AMBIT_MAX_ANCESTORS      16

/* Bloom filter parameters for GiST internal entries (512 bytes = 4096 bits) */
#define AMBIT_BLOOM_WORDS        64
#define AMBIT_BLOOM_BITS         (AMBIT_BLOOM_WORDS * 64)
#define AMBIT_BLOOM_SATURATED    3480  /* >85% bits set -> skip probing */
#define AMBIT_MAX_BLOOM_SCOPES   256

/* Role modes in ambit.db_roles */
typedef enum AmbitRoleMode
{
    AMBIT_ROLE_UNREGISTERED = 0,
    AMBIT_ROLE_ADMIN        = 1,
    AMBIT_ROLE_DIRECT       = 2,
    AMBIT_ROLE_DELEGATE     = 3
} AmbitRoleMode;

typedef struct AmbitRoleInfo
{
    AmbitRoleMode mode;
    char          principal_id[AMBIT_MAX_PRINCIPAL_LEN];
    bool          has_principal_id;
    char          allowed_scope[AMBIT_MAX_PRINCIPAL_LEN];
    bool          has_allowed_scope;
    bool          read_only;
} AmbitRoleInfo;

/* SplitMix64 Ancestor Bloom Filter (4,096 bits, k = 3) shared by GiST & Planner */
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

/* Sorted disjoint inclusive Euler interval [lo, hi] */
typedef struct AmbitInterval
{
    uint64 lo;
    uint64 hi;
} AmbitInterval;

/* Cached effective authorization intervals for (principal, permission) */
typedef struct AmbitAuthSet
{
    bool           is_admin;
    uint32         n_intervals;
    uint32         n_scopes;
    AmbitInterval *intervals;   /* allocated in caller's context or tx cache */
    uint64        *scope_tins;  /* minimal scope tins for Bloom probing */
} AmbitAuthSet;

/* Varlena key flags */
#define AMBIT_KEY_LEAF          0x01
#define AMBIT_KEY_INTERNAL      0x02
#define AMBIT_KEY_ANC_TRUNCATED 0x04

typedef struct AmbitKeyHeader
{
    int32  vl_len_;
    uint8  flags;
    uint8  meta;
    uint16 reserved;
} AmbitKeyHeader;

typedef struct AmbitKeyLeaf
{
    int32  vl_len_;
    uint8  flags;        /* AMBIT_KEY_LEAF (| AMBIT_KEY_ANC_TRUNCATED) */
    uint8  n_anc;        /* 1..AMBIT_MAX_ANCESTORS */
    uint16 reserved;
    double sort_val;
    int64  tie_key;
    uint64 tin;
    uint64 anc_tins[FLEXIBLE_ARRAY_MEMBER];
} AmbitKeyLeaf;

typedef struct AmbitKeyInternal
{
    int32  vl_len_;
    uint8  flags;            /* AMBIT_KEY_INTERNAL */
    uint8  bloom_saturated;  /* 1 if saturated or ancestor list truncated */
    uint16 reserved;
    double min_sort;
    int64  min_tie;
    double max_sort;
    int64  max_tie;
    uint64 min_tin;
    uint64 max_tin;
    uint64 bloom[AMBIT_BLOOM_WORDS];
} AmbitKeyInternal;

/* Fixed 16-byte bounding box for lightweight bigint _ambit_tin GiST index */
typedef struct AmbitTinBox
{
    int64 min_tin;
    int64 max_tin;
} AmbitTinBox;

/* Composite 64-byte memcmp-ordered Subtree-Aware Sort+Bloom GiST key (ambit_ckey) */
#define AMBIT_CKEY_SORT_BYTES      64
#define AMBIT_CKEY_MAX_COLS        16

#define AMBIT_CKEY_LEAF            0x01
#define AMBIT_CKEY_INTERNAL        0x02
#define AMBIT_CKEY_ANC_TRUNCATED   0x04
#define AMBIT_CKEY_SORT_TRUNCATED  0x08

typedef struct AmbitCKeyHeader
{
    int32  vl_len_;
    uint8  flags;
    uint8  meta;
    uint8  sort_len;
    uint8  reserved;
} AmbitCKeyHeader;

typedef struct AmbitCKeyLeaf
{
    int32  vl_len_;
    uint8  flags;        /* AMBIT_CKEY_LEAF [| AMBIT_CKEY_ANC_TRUNCATED | AMBIT_CKEY_SORT_TRUNCATED] */
    uint8  n_anc;        /* 1..AMBIT_MAX_ANCESTORS */
    uint8  sort_len;     /* 0..AMBIT_CKEY_SORT_BYTES */
    uint8  reserved;
    uint8  sort_bytes[AMBIT_CKEY_SORT_BYTES];
    uint64 tin;
    uint64 anc_tins[FLEXIBLE_ARRAY_MEMBER];
} AmbitCKeyLeaf;

typedef struct AmbitCKeyInternal
{
    int32  vl_len_;
    uint8  flags;           /* AMBIT_CKEY_INTERNAL [| AMBIT_CKEY_SORT_TRUNCATED] */
    uint8  bloom_saturated; /* 1 if saturated or ancestor list truncated */
    uint8  reserved1;
    uint8  reserved2;
    uint8  min_sort[AMBIT_CKEY_SORT_BYTES];
    uint8  max_sort[AMBIT_CKEY_SORT_BYTES];
    uint64 min_tin;
    uint64 max_tin;
    uint64 bloom[AMBIT_BLOOM_WORDS];
} AmbitCKeyInternal;

/* Query flags */
#define AMBIT_QFLAG_IS_ADMIN         0x01
#define AMBIT_QFLAG_HAS_CURSOR       0x02
#define AMBIT_QFLAG_DESCENDING       0x04
#define AMBIT_QFLAG_USE_BLOOM        0x08
#define AMBIT_QFLAG_CURSOR_INCLUSIVE 0x10

typedef struct AmbitQuery
{
    int32  vl_len_;
    uint8  flags;
    uint8  reserved1;
    uint16 reserved2;
    double cursor_val;
    int64  cursor_id;
    uint32 n_intervals;
    uint32 n_scopes;
    uint64 min_auth_tin;
    uint64 max_auth_tin;
    /* Followed by:
     *   AmbitInterval intervals[n_intervals];
     *   uint64        scope_tins[n_scopes];
     */
} AmbitQuery;

static inline AmbitInterval *
ambit_query_intervals(const AmbitQuery *q)
{
    return (AmbitInterval *) ((const char *) q + sizeof(AmbitQuery));
}

static inline uint64 *
ambit_query_scopes(const AmbitQuery *q)
{
    return (uint64 *) ((const char *) q + sizeof(AmbitQuery) +
                       (size_t) q->n_intervals * sizeof(AmbitInterval));
}

/* Update target column tracking frame (ExecutorStart -> BEFORE UPDATE trigger) */
#define AMBIT_UPDATE_STACK_MAX   32
#define AMBIT_COLMASK_WORDS      16  /* supports up to 1024 columns */

typedef struct AmbitUpdateFrame
{
    Oid    relid;
    uint64 col_mask[AMBIT_COLMASK_WORDS];
} AmbitUpdateFrame;

typedef struct AmbitSysCtx
{
    Oid userid;
    int sec_context;
    int nestlevel;
} AmbitSysCtx;

/* ============================================================================
 * Cross-module C APIs
 * ============================================================================ */

/* GiST internal pruning modes (PGC_SUSET GUC ambit.gist_prune_mode for ablation) */
typedef enum AmbitGistPruneMode
{
    AMBIT_PRUNE_FULL       = 0,
    AMBIT_PRUNE_EULER_ONLY = 1,
    AMBIT_PRUNE_SORT_ONLY  = 2
} AmbitGistPruneMode;

/* pg_ambit.c */
extern int  ambit_max_statement_timeout_ms;
extern int  ambit_max_work_mem_kb;
extern bool ambit_enforce_limits;
extern int  ambit_gist_prune_mode;

extern void ambit_push_update_frame(Oid relid, const Bitmapset *updated_cols);
extern void ambit_pop_update_frame(void);
extern bool ambit_is_col_in_update_set(Oid relid, AttrNumber attnum);
extern void ambit_reset_update_stack(void);
extern void ambit_queue_resource_delete(const char *res_id);
extern int  ambit_get_pending_delete_count(void);
extern void ambit_truncate_pending_deletes(int count);
extern void ambit_flush_pending_resource_deletes(int base_count);

/* ambit_principal.c */
extern bool ambit_extension_installed(void);
extern void ambit_sys_enter(AmbitSysCtx *ctx);
extern void ambit_sys_exit(const AmbitSysCtx *ctx);
extern void ambit_check_no_role_switch(void);
extern void ambit_lookup_role_by_oid(Oid role_oid, AmbitRoleInfo *info);
extern void ambit_lookup_current_role(AmbitRoleInfo *info);
extern void ambit_require_admin(const char *func_name);
extern bool ambit_resolve_principal(char *out_buf, size_t out_len,
                                    bool *out_is_admin,
                                    char *out_scope_buf, size_t out_scope_len,
                                    bool *out_has_scope,
                                    bool raise_on_error);
extern bool ambit_has_delegate_principal(void);
extern bool ambit_is_protected_table(Oid relid);
extern void ambit_principal_xact_reset(void);
extern void ambit_principal_subxact_callback(SubXactEvent event,
                                             SubTransactionId mySubid,
                                             SubTransactionId parentSubid);
extern const char *ambit_get_active_action(void);
extern const char *ambit_get_active_action_resource(void);
extern const char *ambit_get_active_action_required_permission(void);
extern bool ambit_active_action_allows_catalog_ops(void);
extern bool ambit_active_action_allows_grant_role(const char *role_key);
extern bool ambit_active_action_explicitly_allows_grant_role(const char *role_key);
extern bool ambit_active_action_created_resource(const char *resource_id);
extern void ambit_active_action_record_created_resource(const char *resource_id);
extern void ambit_push_action(const char *action_key,
                              const char *resource_id,
                              const char *required_permission,
                              bool allow_catalog_ops,
                              char **allowed_grant_roles,
                              int n_allowed_grant_roles);
extern void ambit_pop_action(void);
extern bool ambit_is_refreshing_keys(void);
extern void ambit_set_refreshing_keys(bool val);
extern bool ambit_is_in_index_sync(void);
extern void ambit_set_in_index_sync(bool val);
extern bool ambit_is_in_tree_maintenance(void);
extern void ambit_set_in_tree_maintenance(bool val);
extern const char *ambit_get_reparenting_res_id(void);
extern void ambit_set_reparenting_res_id(const char *res_id);

/* ambit_intervals.c */
extern void ambit_intervals_xact_reset(void);
extern void ambit_compute_auth_set(const char *principal_id,
                                   bool is_admin,
                                   const char *allowed_scope,
                                   const char *permission_id,
                                   AmbitAuthSet *out_set);
extern void ambit_compute_auth_set_ext(const char *principal_id,
                                       bool is_admin,
                                       const char *allowed_scope,
                                       const char *permission_id,
                                       const char *target_type_hint,
                                       AmbitAuthSet *out_set);
extern bool ambit_tin_in_intervals(uint64 tin, const AmbitInterval *ivs, uint32 n);
extern bool ambit_range_overlaps_intervals(uint64 lo, uint64 hi,
                                           const AmbitInterval *ivs, uint32 n);
extern bool ambit_can_c(const char *principal_id, bool is_admin,
                        const char *allowed_scope,
                        const char *permission_id, const char *resource_id);
extern bool ambit_get_last_created_tin(const char *res_id, uint64 *out_tin);
extern bool ambit_lookup_resource_tin(const char *res_id, uint64 *out_tin);
extern int ambit_get_resource_ancestors(const char *resource_id,
                                        uint64 *out_tin,
                                        uint64 *out_anc_tins,
                                        int max_anc,
                                        bool *out_truncated);
extern void ambit_create_resource_c(const char *res_id,
                                    const char *parent_id,
                                    const char *resource_type,
                                    const char *name);
extern void ambit_refresh_sort_indexes_for_subtree(uint64 sub_tin, uint64 sub_tout);
extern void ambit_refresh_all_sort_indexes(void);

/* ambit_policy.c */
extern void ambit_policy_xact_reset(void);

/* ambit_gist.c */
extern void ambit_gist_xact_reset(void);
extern bool ambit_is_supported_ckey_type(Oid typid);
extern void ambit_encode_single_col_sort(Datum val,
                                         bool isnull,
                                         Oid typid,
                                         Oid collid,
                                         bool is_desc,
                                         bool nulls_first,
                                         uint8 *buf,
                                         int *io_pos,
                                         bool *io_truncated,
                                         bool *out_nondeterministic);
extern void ambit_encode_tuple_ckey_sort(TupleDesc tupdesc,
                                         HeapTuple tuple,
                                         int n_cols,
                                         const int16 *col_attnums,
                                         const Oid *col_collations,
                                         const bool *col_descs,
                                         const bool *col_nulls_first,
                                         uint8 out_bytes[AMBIT_CKEY_SORT_BYTES],
                                         uint8 *out_len,
                                         bool *out_truncated);

/* ambit_planner.c */
extern void ambit_planner_init(void);
extern void ambit_planner_xact_reset(void);

#endif /* AMBIT_H */
