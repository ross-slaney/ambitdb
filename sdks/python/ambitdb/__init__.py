"""
ambitdb v0.6.0 — Thin Python client for AmbitDB (pg_ambit 1.3+).

Supports both synchronous and asynchronous psycopg v3 connections and connection pools
(including tuple_row, dict_row, and namedtuple_row factories) with zero runtime bloat.

Licensed under Apache-2.0.
"""

from __future__ import annotations

import base64
import inspect
import json
import re
from collections.abc import Awaitable, Callable, Mapping, Sequence
from dataclasses import dataclass
from datetime import datetime
from typing import Any, Generic, TypeVar
from urllib.parse import quote, urlsplit, urlunsplit

__version__ = "0.6.0"

__all__ = [
    "__version__",
    "AmbitBatchEntry",
    "AmbitPermissionMatrix",
    "AmbitPrincipalLogin",
    "AmbitKeysetPage",
    "allows",
    "allows_batch",
    "grant_role",
    "revoke_role",
    "revoke_grants",
    "upsert_principal",
    "add_group_member",
    "remove_group_member",
    "ensure_resource",
    "set_resource_active",
    "move_resource",
    "delete_resource",
    "define_resource_type",
    "define_role",
    "index_table",
    "create_principal_login",
    "revoke_principal_login",
    "build_principal_connection_string",
    "as_principal",
    "visible_sql",
    "encode_cursor",
    "decode_cursor",
    "slice_keyset_page",
]

T = TypeVar("T")
_SAFE_IDENT_RE = re.compile(r"^[A-Za-z_][A-Za-z0-9_]*$")
_LIBPQ_KV_RE = re.compile(r"\b(user|password)\s*=\s*(?:'(?:\\'|[^'])*'|\S+)", re.IGNORECASE)


@dataclass(frozen=True)
class AmbitBatchEntry:
    permission: str
    resource_id: str
    allowed: bool


class AmbitPermissionMatrix:
    """Evaluated (permission, resource_id) -> bool matrix returned by allows_batch()."""

    def __init__(self, entries: Sequence[AmbitBatchEntry]) -> None:
        self.entries: tuple[AmbitBatchEntry, ...] = tuple(entries)
        self._map: dict[tuple[str, str], bool] = {
            (e.permission, e.resource_id): e.allowed for e in self.entries
        }

    def can(self, permission: str, resource_id: str) -> bool:
        return self._map.get((permission, resource_id), False)

    def __getitem__(self, key: tuple[str, str]) -> bool:
        return self.can(key[0], key[1])

    def allowed_resources(self, permission: str) -> list[str]:
        return [e.resource_id for e in self.entries if e.allowed and e.permission == permission]

    def for_resource(self, resource_id: str) -> dict[str, bool]:
        return {e.permission: e.allowed for e in self.entries if e.resource_id == resource_id}


@dataclass(frozen=True)
class AmbitPrincipalLogin:
    pg_role: str
    password: str
    principal_id: str
    scope_resource_id: str | None

    def build_connection_string(self, base_conninfo: str) -> str:
        """Builds a PostgreSQL URL or libpq conninfo string using this principal login's credentials."""
        return build_principal_connection_string(base_conninfo, self)


@dataclass(frozen=True)
class AmbitKeysetPage(Generic[T]):
    items: list[T]
    next_cursor: str | None
    has_more: bool


def _field(row: Any, index: int, key: str) -> Any:
    if isinstance(row, Mapping):
        return row[key]
    if isinstance(row, Sequence):
        if hasattr(row, "_fields") and key in getattr(row, "_fields", ()):
            return getattr(row, key)
        return row[index]
    if hasattr(row, key):
        return getattr(row, key)
    return row[index]


def _quote_ident(ident: str) -> str:
    if not _SAFE_IDENT_RE.match(ident):
        raise ValueError(f"Invalid SQL identifier {ident!r}.")
    return f'"{ident}"'


def _is_async_target(target: Any) -> bool:
    execute_fn = getattr(target, "execute", None)
    if execute_fn is not None:
        return inspect.iscoroutinefunction(execute_fn)

    conn_fn = getattr(target, "connection", None)
    if callable(conn_fn):
        cls_name = type(target).__name__.lower()
        if "async" in cls_name:
            return True
        if hasattr(target, "aconnection"):
            return False

    cursor_fn = getattr(target, "cursor", None)
    if callable(cursor_fn):
        return inspect.iscoroutinefunction(cursor_fn)

    return False


def _exec_sync(
    target: Any,
    sql: str,
    params: Sequence[Any],
    fetch: str,
) -> Any:
    if not hasattr(target, "execute") and callable(getattr(target, "connection", None)):
        with target.connection() as conn:
            return _exec_sync(conn, sql, params, fetch)

    if hasattr(target, "execute"):
        cur = target.execute(sql, params)
    else:
        cur = target.cursor()
        cur.execute(sql, params)

    if fetch == "one":
        return cur.fetchone()
    if fetch == "all":
        return cur.fetchall()
    return None


async def _exec_async(
    target: Any,
    sql: str,
    params: Sequence[Any],
    fetch: str,
) -> Any:
    if not hasattr(target, "execute") and callable(getattr(target, "connection", None)):
        async with target.connection() as conn:
            return await _exec_async(conn, sql, params, fetch)

    if hasattr(target, "execute"):
        cur = await target.execute(sql, params)
    else:
        cur = target.cursor()
        if inspect.isawaitable(cur):
            cur = await cur
        await cur.execute(sql, params)

    if fetch == "one":
        row = cur.fetchone()
        return await row if inspect.isawaitable(row) else row
    if fetch == "all":
        rows = cur.fetchall()
        return await rows if inspect.isawaitable(rows) else rows
    return None


def _dispatch(
    target: Any,
    sql: str,
    params: Sequence[Any],
    fetch: str,
    transform: Callable[[Any], T],
) -> T | Awaitable[T]:
    if _is_async_target(target):
        async def _run() -> T:
            raw = await _exec_async(target, sql, params, fetch)
            return transform(raw)

        return _run()

    raw = _exec_sync(target, sql, params, fetch)
    return transform(raw)


def _short_circuit(target: Any, value: T) -> T | Awaitable[T]:
    if _is_async_target(target):
        async def _done() -> T:
            return value

        return _done()
    return value


# ============================================================================
# Track 1: Stateless Authorization, Graph Mutation & Table Indexing
# ============================================================================


def allows(
    conn: Any,
    principal_id: str,
    permission: str,
    resource_id: str,
) -> bool | Awaitable[bool]:
    """Statelessly evaluates ambit.allows(principal_id, permission, resource_id) in 1 SQL round-trip."""
    if not principal_id or not principal_id.strip() or not permission or not permission.strip() or not resource_id or not resource_id.strip():
        return _short_circuit(conn, False)

    return _dispatch(
        conn,
        "SELECT ambit.allows(%s, %s, %s) AS allowed",
        (principal_id, permission, resource_id),
        "one",
        lambda row: bool(_field(row, 0, "allowed")) if row is not None else False,
    )


def allows_batch(
    conn: Any,
    principal_id: str,
    permissions: Sequence[str],
    resource_ids: Sequence[str],
) -> AmbitPermissionMatrix | Awaitable[AmbitPermissionMatrix]:
    """Statelessly evaluates the Cartesian matrix of permissions x resource_ids for principal_id."""
    unique_perms = list(dict.fromkeys(p for p in permissions if p and p.strip()))
    unique_res = list(dict.fromkeys(r for r in resource_ids if r and r.strip()))

    if not principal_id or not principal_id.strip() or not unique_perms or not unique_res:
        return _short_circuit(conn, AmbitPermissionMatrix(()))

    def _to_matrix(rows: Sequence[Any]) -> AmbitPermissionMatrix:
        return AmbitPermissionMatrix(
            [
                AmbitBatchEntry(
                    permission=str(_field(r, 0, "permission")),
                    resource_id=str(_field(r, 1, "resource_id")),
                    allowed=bool(_field(r, 2, "allowed")),
                )
                for r in (rows or ())
            ]
        )

    return _dispatch(
        conn,
        "SELECT permission, resource_id, allowed FROM ambit.allows_batch(%s, %s::text[], %s::text[])",
        (principal_id, unique_perms, unique_res),
        "all",
        _to_matrix,
    )


def grant_role(
    conn: Any,
    subject_id: str,
    role_key: str,
    resource_id: str,
    *,
    valid_from: datetime | str | None = None,
    valid_until: datetime | str | None = None,
) -> str | Awaitable[str]:
    """Idempotently grants role_key on resource_id to subject_id (auto-creating missing principals)."""
    sql = """
        SELECT ambit.grant_role(
            p_subject_id  => %s,
            p_role_key    => %s,
            p_resource_id => %s,
            p_valid_from  => %s::timestamptz,
            p_valid_until => %s::timestamptz
        ) AS id
    """
    return _dispatch(
        conn,
        sql,
        (subject_id, role_key, resource_id, valid_from, valid_until),
        "one",
        lambda row: str(_field(row, 0, "id")),
    )


def revoke_role(
    conn: Any,
    subject_id: str,
    role_key: str,
    resource_id: str,
) -> int | Awaitable[int]:
    """Revokes role_key on resource_id from subject_id."""
    sql = """
        SELECT ambit.revoke_role(
            p_subject_id  => %s,
            p_role_key    => %s,
            p_resource_id => %s
        ) AS count
    """
    return _dispatch(
        conn,
        sql,
        (subject_id, role_key, resource_id),
        "one",
        lambda row: int(_field(row, 0, "count")) if row is not None else 0,
    )


def revoke_grants(
    conn: Any,
    *,
    subject_ids: Sequence[str] | None = None,
    role_keys: Sequence[str] | None = None,
    resource_ids: Sequence[str] | None = None,
) -> int | Awaitable[int]:
    """Bulk-revokes grants matching any combination of subject_ids, role_keys, and resource_ids."""
    if subject_ids is None and role_keys is None and resource_ids is None:
        raise ValueError("revoke_grants requires at least one of subject_ids, role_keys, or resource_ids.")

    sql = """
        SELECT ambit.revoke_grants(
            p_subject_ids  => %s::text[],
            p_role_keys    => %s::text[],
            p_resource_ids => %s::text[]
        ) AS count
    """
    return _dispatch(
        conn,
        sql,
        (
            list(subject_ids) if subject_ids is not None else None,
            list(role_keys) if role_keys is not None else None,
            list(resource_ids) if resource_ids is not None else None,
        ),
        "one",
        lambda row: int(_field(row, 0, "count")) if row is not None else 0,
    )


def upsert_principal(
    conn: Any,
    principal_id: str,
    *,
    principal_type: str = "user",
    display_name: str = "",
    is_active: bool = True,
    expires_at: datetime | str | None = None,
) -> str | Awaitable[str]:
    """Creates or updates a principal in ambit.principals (with optional expires_at)."""
    sql = """
        SELECT ambit.upsert_principal(
            p_id             => %s,
            p_principal_type => %s,
            p_display_name   => %s,
            p_is_active      => %s,
            p_expires_at     => %s::timestamptz
        ) AS id
    """
    return _dispatch(
        conn,
        sql,
        (principal_id, principal_type, display_name, is_active, expires_at),
        "one",
        lambda row: str(_field(row, 0, "id")) if row is not None else principal_id,
    )


def add_group_member(
    conn: Any,
    group_id: str,
    member_id: str,
) -> None | Awaitable[None]:
    """Adds member_id to group_id in ambit.group_members (auto-creating missing principal/group rows)."""
    return _dispatch(
        conn,
        "SELECT ambit.add_group_member(p_group_id => %s, p_member_id => %s)",
        (group_id, member_id),
        "none",
        lambda _: None,
    )


def remove_group_member(
    conn: Any,
    group_id: str,
    member_id: str,
) -> int | Awaitable[int]:
    """Removes member_id from group_id in ambit.group_members."""
    return _dispatch(
        conn,
        "SELECT ambit.remove_group_member(p_group_id => %s, p_member_id => %s) AS count",
        (group_id, member_id),
        "one",
        lambda row: int(_field(row, 0, "count")) if row is not None else 0,
    )


def ensure_resource(
    conn: Any,
    resource_id: str,
    resource_type: str,
    *,
    parent_id: str | None = None,
    name: str = "",
    is_active: bool = True,
) -> str | Awaitable[str]:
    """Idempotently creates or updates a resource node in ambit.resources."""
    sql = """
        SELECT ambit.ensure_resource(
            p_id            => %s,
            p_resource_type => %s,
            p_parent_id     => %s,
            p_name          => %s,
            p_is_active     => %s
        ) AS id
    """
    return _dispatch(
        conn,
        sql,
        (resource_id, resource_type, parent_id, name, is_active),
        "one",
        lambda row: str(_field(row, 0, "id")) if row is not None else resource_id,
    )


def set_resource_active(
    conn: Any,
    resource_id: str,
    is_active: bool,
) -> int | Awaitable[int]:
    return _dispatch(
        conn,
        "SELECT ambit.set_resource_active(p_id => %s, p_is_active => %s) AS count",
        (resource_id, is_active),
        "one",
        lambda row: int(_field(row, 0, "count")) if row is not None else 0,
    )


def move_resource(
    conn: Any,
    resource_id: str,
    new_parent_id: str | None,
) -> int | Awaitable[int]:
    return _dispatch(
        conn,
        "SELECT ambit.move_resource(p_id => %s, p_new_parent_id => %s) AS count",
        (resource_id, new_parent_id),
        "one",
        lambda row: int(_field(row, 0, "count")) if row is not None else 0,
    )


def delete_resource(
    conn: Any,
    resource_id: str,
) -> int | Awaitable[int]:
    return _dispatch(
        conn,
        "SELECT ambit.delete_resource(p_id => %s) AS count",
        (resource_id,),
        "one",
        lambda row: int(_field(row, 0, "count")) if row is not None else 0,
    )


def define_resource_type(
    conn: Any,
    type_id: str,
    allowed_parents: Sequence[str] | None = None,
) -> None | Awaitable[None]:
    return _dispatch(
        conn,
        "SELECT ambit.define_resource_type(p_id => %s, p_allowed_parents => %s::text[])",
        (type_id, list(allowed_parents) if allowed_parents is not None else []),
        "none",
        lambda _: None,
    )


def define_role(
    conn: Any,
    role_id: str,
    permissions: Sequence[str],
    *,
    name: str | None = None,
) -> None | Awaitable[None]:
    return _dispatch(
        conn,
        "SELECT ambit.define_role(p_id => %s, p_permissions => %s::text[], p_name => %s)",
        (role_id, list(permissions), name),
        "none",
        lambda _: None,
    )


def index_table(
    conn: Any,
    table_name: str,
    *,
    resource_column: str = "resource_id",
    resource_type: str | None = None,
    owns_resource: bool = False,
    parent_column: str | None = None,
    parent_table: str | None = None,
    creator_role: str | None = None,
) -> None | Awaitable[None]:
    """Registers table_name as a Track 1 AmbitDB resource table without enabling RLS."""
    sql = """
        SELECT ambit.index_table(
            p_table           => %s::regclass,
            p_resource_column => %s,
            p_resource_type   => %s,
            p_owns_resource   => %s,
            p_parent_column   => %s,
            p_parent_table    => CASE WHEN %s::text IS NULL THEN NULL ELSE %s::regclass END,
            p_creator_role    => %s
        )
    """
    return _dispatch(
        conn,
        sql,
        (
            table_name,
            resource_column,
            resource_type,
            owns_resource,
            parent_column,
            parent_table,
            parent_table,
            creator_role,
        ),
        "none",
        lambda _: None,
    )


# ============================================================================
# Track 2: Per-Principal Logins & Scoped Delegate Context Manager
# ============================================================================


def build_principal_connection_string(
    base_conninfo: str,
    login: AmbitPrincipalLogin,
) -> str:
    """Replaces user & password in either a postgres:// URL or a libpq key=value conninfo string."""
    stripped = base_conninfo.strip()
    if stripped.startswith(("postgres://", "postgresql://")):
        parts = urlsplit(stripped)
        host_port = parts.hostname or "localhost"
        if ":" in host_port and not host_port.startswith("["):
            host_port = f"[{host_port}]"
        if parts.port is not None:
            host_port = f"{host_port}:{parts.port}"
        userinfo = f"{quote(login.pg_role, safe='')}:{quote(login.password, safe='')}"
        netloc = f"{userinfo}@{host_port}"
        return urlunsplit((parts.scheme, netloc, parts.path, parts.query, parts.fragment))

    def _quote_kv(val: str) -> str:
        if not val or any(ch.isspace() or ch in ("'", "\\") for ch in val):
            escaped = val.replace("\\", "\\\\").replace("'", "\\'")
            return f"'{escaped}'"
        return val

    cleaned = _LIBPQ_KV_RE.sub("", stripped).strip()
    prefix = f"{cleaned} " if cleaned else ""
    return f"{prefix}user={_quote_kv(login.pg_role)} password={_quote_kv(login.password)}"


def create_principal_login(
    conn: Any,
    principal_id: str,
    *,
    password: str | None = None,
    scope_resource_id: str | None = None,
    read_only: bool = False,
) -> AmbitPrincipalLogin | Awaitable[AmbitPrincipalLogin]:
    """Mints or rotates a dedicated PostgreSQL login bound 1-to-1 to principal_id."""
    sql = """
        SELECT pg_role, password, principal_id, scope_resource_id
        FROM ambit.create_principal_login(
            p_principal_id      => %s,
            p_password          => %s,
            p_scope_resource_id => %s,
            p_read_only         => %s
        )
    """

    def _parse(row: Any) -> AmbitPrincipalLogin:
        if row is None:
            raise RuntimeError(f"ambit.create_principal_login returned no row for {principal_id!r}.")
        scope = _field(row, 3, "scope_resource_id")
        return AmbitPrincipalLogin(
            pg_role=str(_field(row, 0, "pg_role")),
            password=str(_field(row, 1, "password")),
            principal_id=str(_field(row, 2, "principal_id")),
            scope_resource_id=str(scope) if scope is not None else None,
        )

    return _dispatch(conn, sql, (principal_id, password, scope_resource_id, read_only), "one", _parse)


def revoke_principal_login(
    conn: Any,
    principal_id: str,
) -> int | Awaitable[int]:
    """Revokes and drops the dedicated PostgreSQL login bound to principal_id."""
    return _dispatch(
        conn,
        "SELECT ambit.revoke_principal_login(p_principal_id => %s) AS count",
        (principal_id,),
        "one",
        lambda row: int(_field(row, 0, "count")) if row is not None else 0,
    )


class _AsPrincipalContext:
    """Dual sync/async context manager for Track 2 ambit.set_principal transaction binding."""

    def __init__(self, target: Any, principal_id: str, read_only: bool) -> None:
        if not principal_id or not principal_id.strip():
            raise ValueError("principal_id must be a non-empty string.")
        self._target = target
        self._principal_id = principal_id.strip()
        self._read_only = read_only
        self._pool_cm: Any = None
        self._tx_cm: Any = None
        self._conn: Any = None
        self._manual_tx = False

    def __enter__(self) -> Any:
        target = self._target
        if not hasattr(target, "execute") and callable(getattr(target, "connection", None)):
            self._pool_cm = target.connection()
            conn = self._pool_cm.__enter__()
        else:
            conn = target
        self._conn = conn

        try:
            if callable(getattr(conn, "transaction", None)):
                self._tx_cm = conn.transaction()
                self._tx_cm.__enter__()
            else:
                self._manual_tx = True
                _exec_sync(conn, "BEGIN", (), "none")

            if self._read_only:
                _exec_sync(conn, "SET TRANSACTION READ ONLY", (), "none")
            _exec_sync(conn, "SELECT ambit.set_principal(%s)", (self._principal_id,), "none")
            return conn
        except BaseException as exc:
            self._cleanup_sync(type(exc), exc, exc.__traceback__)
            raise

    def __exit__(self, exc_type: Any, exc_val: Any, exc_tb: Any) -> bool:
        self._cleanup_sync(exc_type, exc_val, exc_tb)
        return False

    def _cleanup_sync(self, exc_type: Any, exc_val: Any, exc_tb: Any) -> None:
        try:
            if self._tx_cm is not None:
                tx_cm, self._tx_cm = self._tx_cm, None
                tx_cm.__exit__(exc_type, exc_val, exc_tb)
            elif self._manual_tx and self._conn is not None:
                self._manual_tx = False
                if exc_type is None:
                    _exec_sync(self._conn, "COMMIT", (), "none")
                else:
                    try:
                        _exec_sync(self._conn, "ROLLBACK", (), "none")
                    except Exception:
                        pass
        finally:
            if self._pool_cm is not None:
                pool_cm, self._pool_cm = self._pool_cm, None
                pool_cm.__exit__(exc_type, exc_val, exc_tb)

    async def __aenter__(self) -> Any:
        target = self._target
        if not hasattr(target, "execute") and callable(getattr(target, "connection", None)):
            self._pool_cm = target.connection()
            conn = await self._pool_cm.__aenter__()
        else:
            conn = target
        self._conn = conn

        try:
            if callable(getattr(conn, "transaction", None)):
                self._tx_cm = conn.transaction()
                await self._tx_cm.__aenter__()
            else:
                self._manual_tx = True
                await _exec_async(conn, "BEGIN", (), "none")

            if self._read_only:
                await _exec_async(conn, "SET TRANSACTION READ ONLY", (), "none")
            await _exec_async(conn, "SELECT ambit.set_principal(%s)", (self._principal_id,), "none")
            return conn
        except BaseException as exc:
            await self._cleanup_async(type(exc), exc, exc.__traceback__)
            raise

    async def __aexit__(self, exc_type: Any, exc_val: Any, exc_tb: Any) -> bool:
        await self._cleanup_async(exc_type, exc_val, exc_tb)
        return False

    async def _cleanup_async(self, exc_type: Any, exc_val: Any, exc_tb: Any) -> None:
        try:
            if self._tx_cm is not None:
                tx_cm, self._tx_cm = self._tx_cm, None
                await tx_cm.__aexit__(exc_type, exc_val, exc_tb)
            elif self._manual_tx and self._conn is not None:
                self._manual_tx = False
                if exc_type is None:
                    await _exec_async(self._conn, "COMMIT", (), "none")
                else:
                    try:
                        await _exec_async(self._conn, "ROLLBACK", (), "none")
                    except Exception:
                        pass
        finally:
            if self._pool_cm is not None:
                pool_cm, self._pool_cm = self._pool_cm, None
                await pool_cm.__aexit__(exc_type, exc_val, exc_tb)


def as_principal(
    conn_or_pool: Any,
    principal_id: str,
    *,
    read_only: bool = False,
) -> _AsPrincipalContext:
    """
    Track 2 context manager (supports both `with` and `async with`) that opens a transaction,
    binds `ambit.set_principal(principal_id)`, yields the connection, and commits/rolls back cleanly.
    """
    return _AsPrincipalContext(conn_or_pool, principal_id, read_only)


# ============================================================================
# Stateless SQL `ambit.visible` Fragment & Opaque URL-Safe Keyset Cursors
# ============================================================================


def visible_sql(
    resource_column: str = "resource_id",
    principal_placeholder: str = "%s",
    permission_placeholder: str = "%s",
    *,
    is_array: bool = False,
) -> str:
    """Builds a safe parameterized `ambit.visible("resource_id", %s, %s)` SQL predicate fragment."""
    parts = resource_column.split(".")
    if not 1 <= len(parts) <= 2:
        raise ValueError(f"Invalid resource column reference {resource_column!r}.")
    col_sql = ".".join(_quote_ident(p) for p in parts)
    cast = "::text[]" if is_array else ""
    return f"ambit.visible({col_sql}, {principal_placeholder}{cast}, {permission_placeholder})"


def encode_cursor(payload: Any) -> str:
    """Encodes a keyset pagination cursor payload into an opaque URL-safe base64 string."""
    raw = json.dumps(payload, separators=(",", ":"), ensure_ascii=False).encode("utf-8")
    return base64.urlsafe_b64encode(raw).decode("ascii").rstrip("=")


def decode_cursor(cursor: str) -> Any:
    """Decodes an opaque URL-safe base64 keyset pagination cursor produced by encode_cursor."""
    if not cursor or not isinstance(cursor, str):
        raise ValueError("Invalid pagination cursor.")
    if len(cursor) % 4 == 1:
        raise ValueError("Invalid pagination cursor.")
    pad = (-len(cursor)) % 4
    try:
        raw = base64.urlsafe_b64decode(cursor + ("=" * pad))
        return json.loads(raw.decode("utf-8"))
    except Exception as exc:
        raise ValueError("Invalid pagination cursor.") from exc


def slice_keyset_page(
    rows_with_sentinel: Sequence[T],
    page_size: int,
    get_cursor_payload: Callable[[T], Any],
) -> AmbitKeysetPage[T]:
    """Slices a `LIMIT (page_size + 1)` result list into an AmbitKeysetPage."""
    if page_size <= 0:
        raise ValueError("page_size must be positive.")
    has_more = len(rows_with_sentinel) > page_size
    items = list(rows_with_sentinel[:page_size]) if has_more else list(rows_with_sentinel)
    next_cursor = encode_cursor(get_cursor_payload(items[-1])) if has_more and items else None
    return AmbitKeysetPage(items=items, next_cursor=next_cursor, has_more=has_more)
