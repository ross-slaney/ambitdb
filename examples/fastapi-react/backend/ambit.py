"""Thin psycopg3 helper for scoping pooled connections to an AmbitDB principal."""

from __future__ import annotations

from collections.abc import Iterator
from contextlib import contextmanager
from typing import Any

import psycopg
from psycopg.rows import dict_row
from psycopg_pool import ConnectionPool


class AmbitPool:
    """One shared psycopg3 pool that binds each transaction to a single principal."""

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

    def __enter__(self) -> AmbitPool:
        self.open()
        return self

    def __exit__(self, *_: object) -> None:
        self.close()

    @contextmanager
    def as_principal(
        self,
        principal: str,
        *,
        read_only: bool = True,
    ) -> Iterator[psycopg.Cursor[dict[str, Any]]]:
        """Run queries in a transaction scoped to ``principal`` via ambit.set_principal."""
        if not principal or not principal.strip():
            raise ValueError("principal must be a non-empty string")

        with self._pool.connection() as conn:
            with conn.transaction():
                with conn.cursor() as cur:
                    if read_only:
                        cur.execute("SET TRANSACTION READ ONLY")
                    cur.execute("SELECT ambit.set_principal(%s)", (principal,))
                    yield cur
