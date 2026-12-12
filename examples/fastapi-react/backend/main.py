"""FastAPI backend in AmbitDB v0.7.0 Track 1 — Stateless Backend Mode."""

from __future__ import annotations

import os
from collections.abc import AsyncIterator
from contextlib import asynccontextmanager
from typing import Any, Literal
from uuid import UUID

import psycopg
from fastapi import Depends, FastAPI, Header, HTTPException, Query, Request, Response, status
from fastapi.middleware.cors import CORSMiddleware
from fastapi.responses import JSONResponse
from pydantic import BaseModel, Field

import ambit
from ambit import AmbitPool

DEFAULT_DATABASE_URL = "postgresql://postgres@localhost:5432/ambit_demo"

SQL_LIST_PROJECTS = (
    "SELECT id, org_id, resource_id, name, description, created_at "
    "FROM app.projects "
    "WHERE ambit.visible(resource_id, %(principal_id)s, 'project.read') "
    "ORDER BY name ASC, id ASC "
    "LIMIT %(limit)s"
)

SQL_LIST_PROJECT_TASKS = (
    "SELECT id, project_id, resource_id, title, status, completed_at, created_at "
    "FROM app.tasks "
    "WHERE project_id = %(project_id)s "
    "AND ambit.visible(resource_id, %(principal_id)s, 'task.read') "
    "ORDER BY created_at ASC, id ASC "
    "LIMIT %(limit)s"
)

SQL_LIST_TASKS = (
    "SELECT id, project_id, resource_id, title, status, completed_at, created_at "
    "FROM app.tasks "
    "WHERE ambit.visible(resource_id, %(principal_id)s, 'task.read') "
    "ORDER BY created_at DESC, id DESC "
    "LIMIT %(limit)s"
)

SQL_LIST_TASKS_BY_STATUS = (
    "SELECT id, project_id, resource_id, title, status, completed_at, created_at "
    "FROM app.tasks "
    "WHERE status = %(status)s "
    "AND ambit.visible(resource_id, %(principal_id)s, 'task.read') "
    "ORDER BY created_at DESC, id DESC "
    "LIMIT %(limit)s"
)

SQL_FIND_PROJECT_RESOURCE = (
    "SELECT id, resource_id FROM app.projects WHERE id = %(project_id)s"
)

SQL_FIND_TASK_RESOURCE = (
    "SELECT id, project_id, resource_id FROM app.tasks WHERE id = %(task_id)s"
)

SQL_CREATE_TASK = (
    "INSERT INTO app.tasks (project_id, title) "
    "VALUES (%(project_id)s, %(title)s) "
    "RETURNING id, project_id, resource_id, title, status, completed_at, created_at"
)

SQL_COMPLETE_TASK = (
    "UPDATE app.tasks "
    "SET status = 'completed', completed_at = now() "
    "WHERE id = %(task_id)s "
    "RETURNING id, project_id, resource_id, title, status, completed_at, created_at"
)

SQL_RENAME_TASK = (
    "UPDATE app.tasks "
    "SET title = %(title)s "
    "WHERE id = %(task_id)s "
    "RETURNING id, project_id, resource_id, title, status, completed_at, created_at"
)


class CreateTaskRequest(BaseModel):
    title: str = Field(min_length=1, max_length=200)


class RenameTaskRequest(BaseModel):
    title: str = Field(min_length=1, max_length=200)


class GrantRoleRequest(BaseModel):
    subject_id: str = Field(min_length=1, max_length=128)
    role_key: str = Field(min_length=1, max_length=128)
    resource_id: str = Field(min_length=1, max_length=256)


class AddGroupMemberRequest(BaseModel):
    member_id: str = Field(min_length=1, max_length=128)
    org_resource_id: str = Field(min_length=1, max_length=256)


class AmbitForbiddenError(Exception):
    def __init__(self, permission: str, resource_id: str) -> None:
        super().__init__(f"Missing permission '{permission}' on '{resource_id}'.")
        self.permission = permission
        self.resource_id = resource_id


def get_demo_principal(
    x_demo_user: str | None = Header(default=None, alias="X-Demo-User"),
) -> str:
    """Demo authentication stand-in.

    In production, verify an OIDC/JWT access token (Clerk, Auth0, Entra ID, Okta, SqlOS)
    and return the verified subject identifier. AmbitDB handles stateless authorization in C.
    """
    if not x_demo_user or not x_demo_user.strip():
        raise HTTPException(
            status_code=status.HTTP_401_UNAUTHORIZED,
            detail="Missing X-Demo-User header.",
        )
    return x_demo_user.strip()


def _debug_sql_enabled() -> bool:
    return os.getenv("AMBIT_DEBUG_SQL", "").strip().lower() in {"1", "true", "yes"}


def _trace_headers(principal: str, *, sql: str) -> dict[str, str]:
    compact_sql = " ".join(sql.split())
    return {
        "X-Ambit-Principal": principal,
        "X-Ambit-Tx": "STATELESS (AUTOCOMMIT)",
        "X-Ambit-SQL": compact_sql,
    }


def _record_trace(
    request: Request,
    response: Response,
    principal: str,
    *,
    sql: str,
) -> None:
    if not _debug_sql_enabled():
        return
    headers = _trace_headers(principal, sql=sql)
    request.state.ambit_trace = {"headers": headers, "sql": headers["X-Ambit-SQL"]}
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
        title="AmbitDB FastAPI + React Example (Track 1 Stateless)",
        version="0.7.0",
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

    def _forbidden_json(
        request: Request,
        *,
        message: str,
        sqlstate: str = "42501",
        permission: str | None = None,
    ) -> JSONResponse:
        detail: dict[str, Any] = {
            "error": "permission_denied",
            "sqlstate": sqlstate,
            "message": message,
        }
        if permission:
            detail["permission"] = permission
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

    @app.exception_handler(AmbitForbiddenError)
    async def handle_ambit_forbidden(
        request: Request,
        exc: AmbitForbiddenError,
    ) -> JSONResponse:
        return _forbidden_json(
            request,
            message="Access denied.",
            permission=exc.permission,
        )

    @app.exception_handler(psycopg.errors.InsufficientPrivilege)
    async def handle_insufficient_privilege(
        request: Request,
        exc: psycopg.errors.InsufficientPrivilege,
    ) -> JSONResponse:
        return _forbidden_json(
            request,
            message=exc.diag.message_primary or "Access denied.",
            sqlstate=exc.sqlstate or "42501",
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
        limit: int = Query(default=50, ge=1, le=200),
        principal: str = Depends(get_demo_principal),
    ) -> list[dict[str, Any]]:
        _record_trace(request, response, principal, sql=SQL_LIST_PROJECTS)
        with pool.connection() as conn:
            return conn.execute(
                SQL_LIST_PROJECTS,
                {"principal_id": principal, "limit": limit},
            ).fetchall()

    @app.get("/api/projects/{project_id}/tasks")
    def list_project_tasks(
        project_id: UUID,
        request: Request,
        response: Response,
        limit: int = Query(default=50, ge=1, le=200),
        principal: str = Depends(get_demo_principal),
    ) -> list[dict[str, Any]]:
        _record_trace(request, response, principal, sql=SQL_LIST_PROJECT_TASKS)
        with pool.connection() as conn:
            return conn.execute(
                SQL_LIST_PROJECT_TASKS,
                {
                    "project_id": project_id,
                    "principal_id": principal,
                    "limit": limit,
                },
            ).fetchall()

    @app.get("/api/tasks")
    def list_tasks(
        request: Request,
        response: Response,
        task_status: Literal["open", "completed"] | None = Query(
            default=None, alias="status"
        ),
        limit: int = Query(default=50, ge=1, le=200),
        principal: str = Depends(get_demo_principal),
    ) -> list[dict[str, Any]]:
        sql = SQL_LIST_TASKS_BY_STATUS if task_status else SQL_LIST_TASKS
        _record_trace(request, response, principal, sql=sql)
        params: dict[str, Any] = {"principal_id": principal, "limit": limit}
        if task_status:
            params["status"] = task_status
        with pool.connection() as conn:
            return conn.execute(sql, params).fetchall()

    @app.post("/api/projects/{project_id}/tasks", status_code=status.HTTP_201_CREATED)
    def create_task(
        project_id: UUID,
        body: CreateTaskRequest,
        request: Request,
        response: Response,
        principal: str = Depends(get_demo_principal),
    ) -> dict[str, Any]:
        _record_trace(request, response, principal, sql=SQL_CREATE_TASK)
        with pool.connection() as conn:
            project = conn.execute(
                SQL_FIND_PROJECT_RESOURCE, {"project_id": project_id}
            ).fetchone()
            if project is None or not ambit.allows(
                conn, principal, "project.read", project["resource_id"]
            ):
                raise HTTPException(
                    status_code=status.HTTP_404_NOT_FOUND,
                    detail="Project not found.",
                )

            if not ambit.allows(conn, principal, "task.create", project["resource_id"]):
                raise AmbitForbiddenError("task.create", project["resource_id"])

            created = conn.execute(
                SQL_CREATE_TASK,
                {"project_id": project_id, "title": body.title.strip()},
            ).fetchone()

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
        _record_trace(request, response, principal, sql=SQL_COMPLETE_TASK)
        with pool.connection() as conn:
            task = conn.execute(
                SQL_FIND_TASK_RESOURCE, {"task_id": task_id}
            ).fetchone()
            if task is None or not ambit.allows(
                conn, principal, "task.read", task["resource_id"]
            ):
                raise HTTPException(
                    status_code=status.HTTP_404_NOT_FOUND,
                    detail="Task not found.",
                )

            if not ambit.allows(conn, principal, "task.complete", task["resource_id"]):
                raise AmbitForbiddenError("task.complete", task["resource_id"])

            updated = conn.execute(
                SQL_COMPLETE_TASK, {"task_id": task_id}
            ).fetchone()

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
        _record_trace(request, response, principal, sql=SQL_RENAME_TASK)
        with pool.connection() as conn:
            task = conn.execute(
                SQL_FIND_TASK_RESOURCE, {"task_id": task_id}
            ).fetchone()
            if task is None or not ambit.allows(
                conn, principal, "task.read", task["resource_id"]
            ):
                raise HTTPException(
                    status_code=status.HTTP_404_NOT_FOUND,
                    detail="Task not found.",
                )

            if not ambit.allows(conn, principal, "project.write", task["resource_id"]):
                raise AmbitForbiddenError("project.write", task["resource_id"])

            updated = conn.execute(
                SQL_RENAME_TASK,
                {"title": body.title.strip(), "task_id": task_id},
            ).fetchone()

        if updated is None:
            raise HTTPException(
                status_code=status.HTTP_404_NOT_FOUND,
                detail="Task not found.",
            )
        return updated

    @app.post("/api/grants")
    def create_grant(
        body: GrantRoleRequest,
        request: Request,
        response: Response,
        principal: str = Depends(get_demo_principal),
    ) -> dict[str, Any]:
        _record_trace(
            request,
            response,
            principal,
            sql="SELECT ambit.grant_role(%(subject_id)s, %(role_key)s, %(resource_id)s)",
        )
        with pool.connection() as conn:
            if not ambit.allows(conn, principal, "org.manage_access", body.resource_id):
                raise AmbitForbiddenError("org.manage_access", body.resource_id)

            grant_id = ambit.grant_role(
                conn,
                body.subject_id.strip(),
                body.role_key.strip(),
                body.resource_id.strip(),
            )
        return {
            "grant_id": grant_id,
            "subject_id": body.subject_id.strip(),
            "role_key": body.role_key.strip(),
            "resource_id": body.resource_id.strip(),
        }

    @app.delete("/api/grants")
    def delete_grant(
        subject_id: str,
        role_key: str,
        resource_id: str,
        request: Request,
        response: Response,
        principal: str = Depends(get_demo_principal),
    ) -> dict[str, Any]:
        _record_trace(
            request,
            response,
            principal,
            sql="SELECT ambit.revoke_role(%(subject_id)s, %(role_key)s, %(resource_id)s)",
        )
        with pool.connection() as conn:
            if not ambit.allows(conn, principal, "org.manage_access", resource_id):
                raise AmbitForbiddenError("org.manage_access", resource_id)

            revoked = ambit.revoke_role(
                conn,
                subject_id.strip(),
                role_key.strip(),
                resource_id.strip(),
            )
        return {"revoked": revoked}

    @app.post("/api/groups/{group_id}/members")
    def add_member_to_group(
        group_id: str,
        body: AddGroupMemberRequest,
        request: Request,
        response: Response,
        principal: str = Depends(get_demo_principal),
    ) -> dict[str, str]:
        _record_trace(
            request,
            response,
            principal,
            sql="SELECT ambit.add_group_member(%(group_id)s, %(member_id)s)",
        )
        with pool.connection() as conn:
            if not ambit.allows(
                conn, principal, "org.manage_access", body.org_resource_id
            ):
                raise AmbitForbiddenError("org.manage_access", body.org_resource_id)

            ambit.add_group_member(
                conn,
                group_id.strip(),
                body.member_id.strip(),
            )
        return {"group_id": group_id.strip(), "member_id": body.member_id.strip()}

    return app


app = create_app()
