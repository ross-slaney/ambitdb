/**
 * @ambitdb/client v0.7.0
 *
 * Thin, zero-dependency TypeScript client for AmbitDB (pg_ambit 1.3+).
 * Works with node-postgres (`pg.Pool`, `pg.PoolClient`, `pg.Client`) and any compatible SQL driver.
 *
 * Licensed under Apache-2.0.
 */

export interface AmbitQueryResult<TRow = Record<string, unknown>> {
  rows: TRow[];
  rowCount?: number | null;
}

/**
 * Structural query interface compatible with `pg.Pool`, `pg.PoolClient`, `pg.Client`,
 * `@neondatabase/serverless`, and PGlite.
 */
export interface AmbitQueryable {
  query<TRow = Record<string, unknown>>(
    text: string,
    values?: unknown[],
  ): Promise<AmbitQueryResult<TRow>>;
}

export type PrincipalType = "user" | "group" | "service" | "agent" | (string & {});

export interface UpsertPrincipalOptions {
  principalType?: PrincipalType;
  displayName?: string;
  isActive?: boolean;
  expiresAt?: Date | string | null;
}

export interface GrantRoleOptions {
  validFrom?: Date | string | null;
  validUntil?: Date | string | null;
}

export interface RevokeGrantsFilter {
  subjectIds?: readonly string[] | null;
  roleKeys?: readonly string[] | null;
  resourceIds?: readonly string[] | null;
}

export interface EnsureResourceOptions {
  parentId?: string | null;
  name?: string;
  isActive?: boolean;
}

export interface IndexTableOptions {
  resourceColumn?: string;
  resourceType?: string | null;
  ownsResource?: boolean;
  parentColumn?: string | null;
  parentTable?: string | null;
  creatorRole?: string | null;
}

export interface CreatePrincipalLoginOptions {
  password?: string | null;
  scopeResourceId?: string | null;
  readOnly?: boolean;
}

export interface AmbitPrincipalLogin {
  pgRole: string;
  password: string;
  principalId: string;
  scopeResourceId: string | null;
  /**
   * Builds a `postgres://` connection URL derived from `baseConnectionUrl` with
   * `username` and `password` replaced by this principal login's credentials.
   */
  buildConnectionString(baseConnectionUrl: string): string;
}

export interface AmbitBatchEntry {
  permission: string;
  resourceId: string;
  allowed: boolean;
}

export class AmbitPermissionMatrix {
  private readonly map = new Map<string, boolean>();
  public readonly entries: readonly AmbitBatchEntry[];

  constructor(entries: readonly AmbitBatchEntry[]) {
    this.entries = entries;
    for (const entry of entries) {
      this.map.set(`${entry.permission}\0${entry.resourceId}`, entry.allowed);
    }
  }

  can(permission: string, resourceId: string): boolean {
    return this.map.get(`${permission}\0${resourceId}`) === true;
  }

  allowedResources(permission: string): string[] {
    const out: string[] = [];
    for (const entry of this.entries) {
      if (entry.allowed && entry.permission === permission) {
        out.push(entry.resourceId);
      }
    }
    return out;
  }

  forResource(resourceId: string): Record<string, boolean> {
    const out: Record<string, boolean> = {};
    for (const entry of this.entries) {
      if (entry.resourceId === resourceId) {
        out[entry.permission] = entry.allowed;
      }
    }
    return out;
  }
}

export interface AmbitKeysetPage<T> {
  items: T[];
  nextCursor: string | null;
  hasMore: boolean;
}

const SAFE_IDENTIFIER_RE = /^[A-Za-z_][A-Za-z0-9_]*$/;

function toIsoOrNull(val: Date | string | null | undefined): string | null {
  if (val === null || val === undefined) return null;
  return val instanceof Date ? val.toISOString() : val;
}

function quoteIdentifierPart(ident: string): string {
  if (!SAFE_IDENTIFIER_RE.test(ident)) {
    throw new Error(`Invalid SQL identifier '${ident}'.`);
  }
  return `"${ident}"`;
}

// ============================================================================
// Track 1: Stateless Authorization, Graph Mutation & Table Indexing
// ============================================================================

/**
 * Statelessly evaluates `ambit.allows(principalId, permission, resourceId)` in 1 SQL round-trip
 * (expanding `principalId`, nested active groups, principal expiration, and Euler intervals in C).
 */
export async function allows(
  db: AmbitQueryable,
  principalId: string,
  permission: string,
  resourceId: string,
): Promise<boolean> {
  if (!principalId?.trim() || !permission?.trim() || !resourceId?.trim()) {
    return false;
  }

  const res = await db.query<{ allowed: boolean }>(
    "SELECT ambit.allows($1, $2, $3) AS allowed",
    [principalId, permission, resourceId],
  );
  return res.rows[0]?.allowed === true;
}

/**
 * Statelessly evaluates the Cartesian matrix of `permissions x resourceIds` for `principalId`
 * in 1 SQL round-trip via `ambit.allows_batch`.
 */
export async function allowsBatch(
  db: AmbitQueryable,
  principalId: string,
  permissions: readonly string[],
  resourceIds: readonly string[],
): Promise<AmbitPermissionMatrix> {
  if (!principalId?.trim()) {
    return new AmbitPermissionMatrix([]);
  }

  const uniquePerms = Array.from(new Set(permissions.filter((p) => p.trim().length > 0)));
  const uniqueRes = Array.from(new Set(resourceIds.filter((r) => r.trim().length > 0)));
  if (uniquePerms.length === 0 || uniqueRes.length === 0) {
    return new AmbitPermissionMatrix([]);
  }

  const res = await db.query<{
    permission: string;
    resource_id: string;
    allowed: boolean;
  }>(
    "SELECT permission, resource_id, allowed FROM ambit.allows_batch($1, $2::text[], $3::text[])",
    [principalId, uniquePerms, uniqueRes],
  );

  return new AmbitPermissionMatrix(
    res.rows.map((r) => ({
      permission: r.permission,
      resourceId: r.resource_id,
      allowed: r.allowed,
    })),
  );
}

/**
 * Idempotently grants `roleKey` on `resourceId` to `subjectId` via `ambit.grant_role`
 * (automatically creating `subjectId` in `ambit.principals` if missing).
 */
export async function grantRole(
  db: AmbitQueryable,
  subjectId: string,
  roleKey: string,
  resourceId: string,
  options?: GrantRoleOptions,
): Promise<string> {
  const res = await db.query<{ id: string }>(
    `SELECT ambit.grant_role(
       p_subject_id  => $1,
       p_role_key    => $2,
       p_resource_id => $3,
       p_valid_from  => $4::timestamptz,
       p_valid_until => $5::timestamptz
     ) AS id`,
    [
      subjectId,
      roleKey,
      resourceId,
      toIsoOrNull(options?.validFrom),
      toIsoOrNull(options?.validUntil),
    ],
  );
  const id = res.rows[0]?.id;
  if (!id) {
    throw new Error("ambit.grant_role returned no grant id.");
  }
  return id;
}

/**
 * Revokes `roleKey` on `resourceId` from `subjectId` via `ambit.revoke_role`.
 */
export async function revokeRole(
  db: AmbitQueryable,
  subjectId: string,
  roleKey: string,
  resourceId: string,
): Promise<number> {
  const res = await db.query<{ count: number }>(
    `SELECT ambit.revoke_role(
       p_subject_id  => $1,
       p_role_key    => $2,
       p_resource_id => $3
     ) AS count`,
    [subjectId, roleKey, resourceId],
  );
  return Number(res.rows[0]?.count ?? 0);
}

/**
 * Bulk-revokes grants matching any combination of `subjectIds`, `roleKeys`, and `resourceIds`.
 */
export async function revokeGrants(
  db: AmbitQueryable,
  filter: RevokeGrantsFilter,
): Promise<number> {
  if (!filter.subjectIds && !filter.roleKeys && !filter.resourceIds) {
    throw new Error("revokeGrants requires at least one filter (subjectIds, roleKeys, or resourceIds).");
  }
  const res = await db.query<{ count: number }>(
    `SELECT ambit.revoke_grants(
       p_subject_ids  => $1::text[],
       p_role_keys    => $2::text[],
       p_resource_ids => $3::text[]
     ) AS count`,
    [
      filter.subjectIds ? Array.from(filter.subjectIds) : null,
      filter.roleKeys ? Array.from(filter.roleKeys) : null,
      filter.resourceIds ? Array.from(filter.resourceIds) : null,
    ],
  );
  return Number(res.rows[0]?.count ?? 0);
}

/**
 * Creates or updates a principal in `ambit.principals` (including optional `expiresAt` for service keys).
 */
export async function upsertPrincipal(
  db: AmbitQueryable,
  principalId: string,
  options?: UpsertPrincipalOptions,
): Promise<string> {
  const res = await db.query<{ id: string }>(
    `SELECT ambit.upsert_principal(
       p_id             => $1,
       p_principal_type => $2,
       p_display_name   => $3,
       p_is_active      => $4,
       p_expires_at     => $5::timestamptz
     ) AS id`,
    [
      principalId,
      options?.principalType ?? "user",
      options?.displayName ?? "",
      options?.isActive ?? true,
      toIsoOrNull(options?.expiresAt),
    ],
  );
  return res.rows[0]?.id ?? principalId;
}

/**
 * Adds `memberId` to `groupId` in `ambit.group_members` (auto-creating missing principal/group rows).
 */
export async function addGroupMember(
  db: AmbitQueryable,
  groupId: string,
  memberId: string,
): Promise<void> {
  await db.query(
    "SELECT ambit.add_group_member(p_group_id => $1, p_member_id => $2)",
    [groupId, memberId],
  );
}

/**
 * Removes `memberId` from `groupId` in `ambit.group_members`.
 */
export async function removeGroupMember(
  db: AmbitQueryable,
  groupId: string,
  memberId: string,
): Promise<number> {
  const res = await db.query<{ count: number }>(
    "SELECT ambit.remove_group_member(p_group_id => $1, p_member_id => $2) AS count",
    [groupId, memberId],
  );
  return Number(res.rows[0]?.count ?? 0);
}

/**
 * Idempotently creates or updates a resource node in `ambit.resources`.
 */
export async function ensureResource(
  db: AmbitQueryable,
  resourceId: string,
  resourceType: string,
  options?: EnsureResourceOptions,
): Promise<string> {
  const res = await db.query<{ id: string }>(
    `SELECT ambit.ensure_resource(
       p_id            => $1,
       p_resource_type => $2,
       p_parent_id     => $3,
       p_name          => $4,
       p_is_active     => $5
     ) AS id`,
    [
      resourceId,
      resourceType,
      options?.parentId ?? null,
      options?.name ?? "",
      options?.isActive ?? true,
    ],
  );
  return res.rows[0]?.id ?? resourceId;
}

export async function setResourceActive(
  db: AmbitQueryable,
  resourceId: string,
  isActive: boolean,
): Promise<number> {
  const res = await db.query<{ count: number }>(
    "SELECT ambit.set_resource_active(p_id => $1, p_is_active => $2) AS count",
    [resourceId, isActive],
  );
  return Number(res.rows[0]?.count ?? 0);
}

export async function moveResource(
  db: AmbitQueryable,
  resourceId: string,
  newParentId: string | null,
): Promise<number> {
  const res = await db.query<{ count: number }>(
    "SELECT ambit.move_resource(p_id => $1, p_new_parent_id => $2) AS count",
    [resourceId, newParentId],
  );
  return Number(res.rows[0]?.count ?? 0);
}

export async function deleteResource(
  db: AmbitQueryable,
  resourceId: string,
): Promise<number> {
  const res = await db.query<{ count: number }>(
    "SELECT ambit.delete_resource(p_id => $1) AS count",
    [resourceId],
  );
  return Number(res.rows[0]?.count ?? 0);
}

export async function defineResourceType(
  db: AmbitQueryable,
  typeId: string,
  allowedParents: readonly string[] = [],
): Promise<void> {
  await db.query(
    "SELECT ambit.define_resource_type(p_id => $1, p_allowed_parents => $2::text[])",
    [typeId, Array.from(allowedParents)],
  );
}

export async function defineRole(
  db: AmbitQueryable,
  roleId: string,
  permissions: readonly string[],
  name?: string | null,
): Promise<void> {
  await db.query(
    "SELECT ambit.define_role(p_id => $1, p_permissions => $2::text[], p_name => $3)",
    [roleId, Array.from(permissions), name ?? null],
  );
}

/**
 * Registers `tableName` as a Track 1 AmbitDB resource table (`ambit.index_table`),
 * mirroring normal B-tree sort indexes into Subtree-Aware Sort+Bloom indexes without enabling RLS.
 */
export async function indexTable(
  db: AmbitQueryable,
  tableName: string,
  options?: IndexTableOptions,
): Promise<void> {
  await db.query(
    `SELECT ambit.index_table(
       p_table           => $1::regclass,
       p_resource_column => $2,
       p_resource_type   => $3,
       p_owns_resource   => $4,
       p_parent_column   => $5,
       p_parent_table    => CASE WHEN $6::text IS NULL THEN NULL ELSE $6::regclass END,
       p_creator_role    => $7
     )`,
    [
      tableName,
      options?.resourceColumn ?? "resource_id",
      options?.resourceType ?? null,
      options?.ownsResource ?? false,
      options?.parentColumn ?? null,
      options?.parentTable ?? null,
      options?.creatorRole ?? null,
    ],
  );
}

// ============================================================================
// Track 2: Per-Principal PostgreSQL Logins & Scoped Delegate Transactions
// ============================================================================

/**
 * Builds a `postgres://` connection URL derived from `baseConnectionUrl` with credentials
 * replaced by `login.pgRole` and `login.password`.
 */
export function buildPrincipalConnectionString(
  baseConnectionUrl: string,
  login: Pick<AmbitPrincipalLogin, "pgRole" | "password">,
): string {
  const url = new URL(baseConnectionUrl);
  url.username = encodeURIComponent(login.pgRole);
  url.password = encodeURIComponent(login.password);
  return url.toString();
}

/**
 * Mints or rotates a dedicated PostgreSQL login bound 1-to-1 to `principalId`
 * (optionally capped to `scopeResourceId` and/or `readOnly`).
 */
export async function createPrincipalLogin(
  db: AmbitQueryable,
  principalId: string,
  options?: CreatePrincipalLoginOptions,
): Promise<AmbitPrincipalLogin> {
  const res = await db.query<{
    pg_role: string;
    password: string;
    principal_id: string;
    scope_resource_id: string | null;
  }>(
    `SELECT pg_role, password, principal_id, scope_resource_id
     FROM ambit.create_principal_login(
       p_principal_id      => $1,
       p_password          => $2,
       p_scope_resource_id => $3,
       p_read_only         => $4
     )`,
    [
      principalId,
      options?.password ?? null,
      options?.scopeResourceId ?? null,
      options?.readOnly ?? false,
    ],
  );

  const row = res.rows[0];
  if (!row) {
    throw new Error(`ambit.create_principal_login returned no row for '${principalId}'.`);
  }

  return {
    pgRole: row.pg_role,
    password: row.password,
    principalId: row.principal_id,
    scopeResourceId: row.scope_resource_id,
    buildConnectionString(baseConnectionUrl: string): string {
      return buildPrincipalConnectionString(baseConnectionUrl, {
        pgRole: row.pg_role,
        password: row.password,
      });
    },
  };
}

/**
 * Revokes and drops the PostgreSQL login bound to `principalId`.
 */
export async function revokePrincipalLogin(
  db: AmbitQueryable,
  principalId: string,
): Promise<number> {
  const res = await db.query<{ count: number }>(
    "SELECT ambit.revoke_principal_login(p_principal_id => $1) AS count",
    [principalId],
  );
  return Number(res.rows[0]?.count ?? 0);
}

/**
 * Track 2 helper: executes `fn` inside a transaction on a dedicated checked-out `PoolClient` / `Client`
 * bound to `principalId` via `ambit.set_principal`.
 */
export async function asPrincipal<T>(
  client: AmbitQueryable,
  principalId: string,
  fn: (txClient: AmbitQueryable) => Promise<T>,
  options?: { readOnly?: boolean },
): Promise<T> {
  await client.query("BEGIN");
  try {
    if (options?.readOnly) {
      await client.query("SET TRANSACTION READ ONLY");
    }
    await client.query("SELECT ambit.set_principal($1)", [principalId]);
    const result = await fn(client);
    await client.query("COMMIT");
    return result;
  } catch (err) {
    try {
      await client.query("ROLLBACK");
    } catch {
      // Ignore rollback errors if connection/transaction was already aborted.
    }
    throw err;
  }
}

// ============================================================================
// Stateless SQL `ambit.visible` Fragment & Opaque URL-Safe Keyset Cursors
// ============================================================================

/**
 * Returns a parameterized SQL predicate fragment `ambit.visible("resource_col", $N, $M)`
 * for Track 1 sorted queries accelerated by `AmbitSubtreeIndexScan`.
 *
 * Accepts either `"resource_id"` or `"alias.resource_id"` as `resourceColumn`.
 */
export function visibleSql(
  resourceColumn: string,
  principalParamIndex: number,
  permissionParamIndex: number,
  options?: { array?: boolean },
): string {
  if (!Number.isInteger(principalParamIndex) || principalParamIndex < 1) {
    throw new Error("principalParamIndex must be a positive 1-based parameter index.");
  }
  if (!Number.isInteger(permissionParamIndex) || permissionParamIndex < 1) {
    throw new Error("permissionParamIndex must be a positive 1-based parameter index.");
  }

  const parts = resourceColumn.split(".");
  if (parts.length < 1 || parts.length > 2) {
    throw new Error(`Invalid resource column reference '${resourceColumn}'.`);
  }
  const colSql = parts.map(quoteIdentifierPart).join(".");
  const cast = options?.array ? "::text[]" : "";
  return `ambit.visible(${colSql}, $${principalParamIndex}${cast}, $${permissionParamIndex})`;
}

/**
 * Encodes a keyset pagination cursor value as an opaque URL-safe base64 string (no padding).
 */
export function encodeCursor<TPayload>(payload: TPayload): string {
  const json = JSON.stringify(payload);
  const bytes = new TextEncoder().encode(json);
  let binary = "";
  for (let i = 0; i < bytes.length; i++) {
    binary += String.fromCharCode(bytes[i]!);
  }
  return btoa(binary).replace(/\+/g, "-").replace(/\//g, "_").replace(/=+$/, "");
}

/**
 * Decodes an opaque URL-safe base64 keyset cursor produced by `encodeCursor`.
 */
export function decodeCursor<TPayload = unknown>(cursor: string): TPayload {
  if (!cursor || typeof cursor !== "string") {
    throw new Error("Invalid pagination cursor.");
  }
  let base64 = cursor.replace(/-/g, "+").replace(/_/g, "/");
  const pad = base64.length % 4;
  if (pad === 2) base64 += "==";
  else if (pad === 3) base64 += "=";
  else if (pad !== 0) throw new Error("Invalid pagination cursor.");

  try {
    const binary = atob(base64);
    const bytes = new Uint8Array(binary.length);
    for (let i = 0; i < binary.length; i++) {
      bytes[i] = binary.charCodeAt(i);
    }
    const json = new TextDecoder().decode(bytes);
    return JSON.parse(json) as TPayload;
  } catch {
    throw new Error("Invalid pagination cursor.");
  }
}

/**
 * Slices a `LIMIT (pageSize + 1)` result set into `{ items, nextCursor, hasMore }`.
 */
export function sliceKeysetPage<T, TCursor>(
  rowsWithSentinel: readonly T[],
  pageSize: number,
  getCursorPayload: (lastItem: T) => TCursor,
): AmbitKeysetPage<T> {
  if (pageSize <= 0) {
    throw new Error("pageSize must be positive.");
  }
  const hasMore = rowsWithSentinel.length > pageSize;
  const items = hasMore ? rowsWithSentinel.slice(0, pageSize) : Array.from(rowsWithSentinel);
  const last = items[items.length - 1];
  const nextCursor = hasMore && last !== undefined ? encodeCursor(getCursorPayload(last)) : null;
  return { items, nextCursor, hasMore };
}
