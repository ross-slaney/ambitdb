"""Boring FastAPI backend that delegates all row and column authorization to AmbitDB."""

from __future__ import annotations

import os
from collections.abc import AsyncIterator
from contextlib import asynccontextmanager
from typing import Any
from uuid import UUID

import psycopg
from fastapi import Depends, FastAPI, Header, HTTPException, Request, Response, status
from fastapi.middleware.cors import CORSMiddleware
from fastapi.responses import JSONResponse
from pydantic import BaseModel, Field

from ambit import AmbitPool

DEFAULT_DATABASE_URL = "postgresql://app_api@localhost:5432/ambit_demo"

SQL_LIST_PROJECTS = (
    "SELECT id, org_id, name, description, created_at "
    "FROM app.projects "
    "ORDER BY name"
)
SQL_LIST_PROJECT_TASKS = (
    "SELECT id, project_id, title, status, completed_at, created_at "
    "FROM app.tasks "
    "WHERE project_id = %s "
    "ORDER BY created_at, id"
)
SQL_LIST_TASKS = (
    "SELECT id, project_id, title, status, completed_at, created_at "
    "FROM app.tasks "
    "ORDER BY created_at, id"
)
SQL_CREATE_TASK = (
    "INSERT INTO app.tasks (project_id, title) "
    "VALUES (%s, %s) "
    "RETURNING id, project_id, title, status, completed_at, created_at"
)
SQL_COMPLETE_TASK = (
    "UPDATE app.tasks "
    "SET status = 'completed', completed_at = now() "
    "WHERE id = %s "
    "RETURNING id, project_id, title, status, completed_at, created_at"
)
SQL_RENAME_TASK = (
    "UPDATE app.tasks "
    "SET title = %s "
    "WHERE id = %s "
    "RETURNING id, project_id, title, status, completed_at, created_at"
)


class CreateTaskRequest(BaseModel):
    title: str = Field(min_length=1, max_length=200)


class RenameTaskRequest(BaseModel):
    title: str = Field(min_length=1, max_length=200)


def get_demo_principal(
    x_demo_user: str | None = Header(default=None, alias="X-Demo-User"),
) -> str:
    """Demo authentication stand-in.

    In production, verify an OIDC/JWT access token here and return the verified
    subject identifier. AmbitDB handles authorization once the principal is set.
    """
    if not x_demo_user or not x_demo_user.strip():
        raise HTTPException(
            status_code=status.HTTP_401_UNAUTHORIZED,
            detail="Missing X-Demo-User header.",
        )
    return x_demo_user.strip()


def _debug_sql_enabled() -> bool:
    return os.getenv("AMBIT_DEBUG_SQL", "").strip().lower() in {"1", "true", "yes"}


def _trace_headers(principal: str, *, read_only: bool, sql: str) -> dict[str, str]:
    return {
        "X-Ambit-Principal": principal,
        "X-Ambit-Tx": "BEGIN READ ONLY" if read_only else "BEGIN",
        "X-Ambit-SQL": sql,
    }


def _record_trace(
    request: Request,
    response: Response,
    principal: str,
    *,
    read_only: bool,
    sql: str,
) -> None:
    if not _debug_sql_enabled():
        return
    headers = _trace_headers(principal, read_only=read_only, sql=sql)
    request.state.ambit_trace = {"headers": headers, "sql": sql}
    for key, value in headers.items():
        response.headers[key] = value


def create_app(database_url: str | None = None) -> FastAPI:
    conninfo = database_url or os.getenv("DATABASE_URL", DEFAULT_DATABASE_URL)
    pool = AmbitPool(conninfo)

    @asynccontextmanager
    async def lifespan(_app: FastAPI) -> AsyncIterator[None]:
        pool.open()
        try:
            yield
        finally:
            pool.close()

    app = FastAPI(
        title="AmbitDB FastAPI + React Example",
        version="0.1.0",
        lifespan=lifespan,
    )
    app.state.pool = pool

    cors_origins = [
        origin.strip()
        for origin in os.getenv(
            "CORS_ORIGINS",
            "http://localhost:5173,http://127.0.0.1:5173",
        ).split(",")
        if origin.strip()
    ]
    app.add_middleware(
        CORSMiddleware,
        allow_origins=cors_origins,
        allow_credentials=False,
        allow_methods=["*"],
        allow_headers=["*"],
        expose_headers=["X-Ambit-Principal", "X-Ambit-Tx", "X-Ambit-SQL"],
    )

    @app.exception_handler(psycopg.errors.InsufficientPrivilege)
    async def handle_insufficient_privilege(
        request: Request,
        exc: psycopg.errors.InsufficientPrivilege,
    ) -> JSONResponse:
        message = exc.diag.message_primary or str(exc)
        detail: dict[str, Any] = {
            "error": "permission_denied",
            "sqlstate": exc.sqlstate or "42501",
            "message": message,
        }
        trace = getattr(request.state, "ambit_trace", None)
        headers: dict[str, str] = {}
        if trace:
            detail["sql"] = trace["sql"]
            headers = trace["headers"]
        return JSONResponse(
            status_code=status.HTTP_403_FORBIDDEN,
            content={"detail": detail},
            headers=headers,
        )

    @app.get("/health")
    def health() -> dict[str, str]:
        if not pool.ping():
            raise HTTPException(
                status_code=status.HTTP_503_SERVICE_UNAVAILABLE,
                detail="Database ping failed.",
            )
        return {"status": "ok", "database": "ok"}

    @app.get("/api/projects")
    def list_projects(
        request: Request,
        response: Response,
        principal: str = Depends(get_demo_principal),
    ) -> list[dict[str, Any]]:
        _record_trace(request, response, principal, read_only=True, sql=SQL_LIST_PROJECTS)
        with pool.as_principal(principal, read_only=True) as cur:
            cur.execute(SQL_LIST_PROJECTS)
            return cur.fetchall()

    @app.get("/api/projects/{project_id}/tasks")
    def list_project_tasks(
        project_id: UUID,
        request: Request,
        response: Response,
        principal: str = Depends(get_demo_principal),
    ) -> list[dict[str, Any]]:
        _record_trace(
            request, response, principal, read_only=True, sql=SQL_LIST_PROJECT_TASKS
        )
        with pool.as_principal(principal, read_only=True) as cur:
            cur.execute(SQL_LIST_PROJECT_TASKS, (project_id,))
            return cur.fetchall()

    @app.get("/api/tasks")
    def list_tasks(
        request: Request,
        response: Response,
        principal: str = Depends(get_demo_principal),
    ) -> list[dict[str, Any]]:
        _record_trace(request, response, principal, read_only=True, sql=SQL_LIST_TASKS)
        with pool.as_principal(principal, read_only=True) as cur:
            cur.execute(SQL_LIST_TASKS)
            return cur.fetchall()

    @app.post("/api/projects/{project_id}/tasks", status_code=status.HTTP_201_CREATED)
    def create_task(
        project_id: UUID,
        body: CreateTaskRequest,
        request: Request,
        response: Response,
        principal: str = Depends(get_demo_principal),
    ) -> dict[str, Any]:
        _record_trace(request, response, principal, read_only=False, sql=SQL_CREATE_TASK)
        try:
            with pool.as_principal(principal, read_only=False) as cur:
                cur.execute(SQL_CREATE_TASK, (project_id, body.title.strip()))
                created = cur.fetchone()
        except psycopg.errors.ForeignKeyViolation as exc:
            raise HTTPException(
                status_code=status.HTTP_404_NOT_FOUND,
                detail="Project not found.",
            ) from exc

        if created is None:
            raise HTTPException(
                status_code=status.HTTP_404_NOT_FOUND,
                detail="Project not found.",
            )
        return created

    @app.patch("/api/tasks/{task_id}/complete")
    def complete_task(
        task_id: UUID,
        request: Request,
        response: Response,
        principal: str = Depends(get_demo_principal),
    ) -> dict[str, Any]:
        _record_trace(
            request, response, principal, read_only=False, sql=SQL_COMPLETE_TASK
        )
        with pool.as_principal(principal, read_only=False) as cur:
            cur.execute(SQL_COMPLETE_TASK, (task_id,))
            updated = cur.fetchone()

        if updated is None:
            raise HTTPException(
                status_code=status.HTTP_404_NOT_FOUND,
                detail="Task not found.",
            )
        return updated

    @app.patch("/api/tasks/{task_id}")
    def rename_task(
        task_id: UUID,
        body: RenameTaskRequest,
        request: Request,
        response: Response,
        principal: str = Depends(get_demo_principal),
    ) -> dict[str, Any]:
        _record_trace(request, response, principal, read_only=False, sql=SQL_RENAME_TASK)
        with pool.as_principal(principal, read_only=False) as cur:
            cur.execute(SQL_RENAME_TASK, (body.title.strip(), task_id))
            updated = cur.fetchone()

        if updated is None:
            raise HTTPException(
                status_code=status.HTTP_404_NOT_FOUND,
                detail="Task not found.",
            )
        return updated

    return app


app = create_app()
