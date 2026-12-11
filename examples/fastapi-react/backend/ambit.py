"""Thin stateless Track 1 helper for AmbitDB (pg_ambit 1.3+) over psycopg v3."""

from __future__ import annotations

from collections.abc import Iterator, Sequence
from contextlib import contextmanager
from datetime import datetime
from typing import Any

import psycopg
from psycopg.rows import dict_row
from psycopg_pool import ConnectionPool


class AmbitPool:
    """One standard psycopg3 connection pool — zero RLS or per-transaction set_principal state."""

    def __init__(self, conninfo: str, *, min_size: int = 2, max_size: int = 20) -> None:
        self._pool = ConnectionPool(
            conninfo=conninfo,
            min_size=min_size,
            max_size=max_size,
            open=False,
            kwargs={"autocommit": True, "row_factory": dict_row},
        )

    def open(self) -> None:
        self._pool.open(wait=True)

    def close(self) -> None:
        self._pool.close()

    def ping(self) -> bool:
        with self._pool.connection() as conn:
            row = conn.execute("SELECT 1 AS ok").fetchone()
            return bool(row and row["ok"] == 1)

    @contextmanager
    def connection(self) -> Iterator[psycopg.Connection[dict[str, Any]]]:
        """Borrows a normal autocommit connection from the shared psycopg3 pool."""
        with self._pool.connection() as conn:
            yield conn

    def __enter__(self) -> AmbitPool:
        self.open()
        return self

    def __exit__(self, *_: object) -> None:
        self.close()


def _field(row: Any, index: int, key: str) -> Any:
    if isinstance(row, dict):
        return row[key]
    return row[index]


def allows(
    conn: psycopg.Connection[Any],
    principal_id: str,
    permission: str,
    resource_id: str,
) -> bool:
    """Statelessly evaluates ambit.allows(principal_id, permission, resource_id) in C (incl. group expansion)."""
    if not principal_id or not principal_id.strip() or not permission or not resource_id:
        return False
    row = conn.execute(
        "SELECT ambit.allows(%s, %s, %s) AS allowed",
        (principal_id.strip(), permission, resource_id),
    ).fetchone()
    return bool(_field(row, 0, "allowed")) if row is not None else False


def allows_batch(
    conn: psycopg.Connection[Any],
    principal_id: str,
    permissions: Sequence[str],
    resource_ids: Sequence[str],
) -> dict[tuple[str, str], bool]:
    """Statelessly evaluates the Cartesian matrix of permissions x resource_ids for principal_id."""
    perms = list(dict.fromkeys(p for p in permissions if p and p.strip()))
    resources = list(dict.fromkeys(r for r in resource_ids if r and r.strip()))
    if not principal_id or not principal_id.strip() or not perms or not resources:
        return {}
    rows = conn.execute(
        "SELECT permission, resource_id, allowed FROM ambit.allows_batch(%s, %s::text[], %s::text[])",
        (principal_id.strip(), perms, resources),
    ).fetchall()
    return {
        (str(_field(r, 0, "permission")), str(_field(r, 1, "resource_id"))): bool(_field(r, 2, "allowed"))
        for r in rows
    }


def grant_role(
    conn: psycopg.Connection[Any],
    subject_id: str,
    role_key: str,
    resource_id: str,
    *,
    valid_from: datetime | str | None = None,
    valid_until: datetime | str | None = None,
) -> str:
    """Idempotently grants role_key on resource_id to subject_id (auto-creating missing principals)."""
    row = conn.execute(
        """
        SELECT ambit.grant_role(
            p_subject_id  => %s,
            p_role_key    => %s,
            p_resource_id => %s,
            p_valid_from  => %s::timestamptz,
            p_valid_until => %s::timestamptz
        ) AS id
        """,
        (subject_id, role_key, resource_id, valid_from, valid_until),
    ).fetchone()
    if row is None:
        raise RuntimeError("ambit.grant_role returned no grant ID.")
    return str(_field(row, 0, "id"))


def revoke_role(
    conn: psycopg.Connection[Any],
    subject_id: str,
    role_key: str,
    resource_id: str,
) -> int:
    """Revokes role_key on resource_id from subject_id."""
    row = conn.execute(
        """
        SELECT ambit.revoke_role(
            p_subject_id  => %s,
            p_role_key    => %s,
            p_resource_id => %s
        ) AS count
        """,
        (subject_id, role_key, resource_id),
    ).fetchone()
    return int(_field(row, 0, "count")) if row is not None else 0


def add_group_member(
    conn: psycopg.Connection[Any],
    group_id: str,
    member_id: str,
) -> None:
    """Adds member_id to group_id in ambit.group_members (auto-creating missing group/user principals)."""
    conn.execute(
        "SELECT ambit.add_group_member(p_group_id => %s, p_member_id => %s)",
        (group_id, member_id),
    )


def remove_group_member(
    conn: psycopg.Connection[Any],
    group_id: str,
    member_id: str,
) -> int:
    """Removes member_id from group_id in ambit.group_members."""
    row = conn.execute(
        "SELECT ambit.remove_group_member(p_group_id => %s, p_member_id => %s) AS count",
        (group_id, member_id),
    ).fetchone()
    return int(_field(row, 0, "count")) if row is not None else 0


def index_table(
    conn: psycopg.Connection[Any],
    table_name: str,
    *,
    resource_column: str = "resource_id",
    resource_type: str | None = None,
    owns_resource: bool = False,
    parent_column: str | None = None,
    parent_table: str | None = None,
) -> None:
    """Registers table_name as a Track 1 AmbitDB resource table without enabling RLS."""
    conn.execute(
        """
        SELECT ambit.index_table(
            p_table           => %s::regclass,
            p_resource_column => %s,
            p_resource_type   => %s,
            p_owns_resource   => %s,
            p_parent_column   => %s,
            p_parent_table    => CASE WHEN %s::text IS NULL THEN NULL ELSE %s::regclass END
        )
        """,
        (
            table_name,
            resource_column,
            resource_type,
            owns_resource,
            parent_column,
            parent_table,
            parent_table,
        ),
    )
