export interface Persona {
  id: string;
  name: string;
  roleLabel: string;
  orgLabel: string;
  summary: string;
}

export const DEMO_PERSONAS: Persona[] = [
  {
    id: "user:alex",
    name: "Alex",
    roleLabel: "Org Admin",
    orgLabel: "Acme Corp",
    summary: "Sees every Acme project and task. Can create, complete, and rename tasks."
  },
  {
    id: "user:maya",
    name: "Maya",
    roleLabel: "Squad Member (Group)",
    orgLabel: "grp:acme-launch-squad",
    summary: "Inherits Launch access via squad group in C. Can complete tasks (200), cannot rename them (403)."
  },
  {
    id: "user:sam",
    name: "Sam",
    roleLabel: "External Guest",
    orgLabel: "1 shared task",
    summary: "Shared on one task only. Sees zero projects and only that single task."
  },
  {
    id: "user:jordan",
    name: "Jordan",
    roleLabel: "Other Org Admin",
    orgLabel: "Globex",
    summary: "Belongs to Globex. Sees zero Acme projects or tasks."
  }
];

export interface Project {
  id: string;
  org_id: string;
  resource_id?: string;
  name: string;
  description: string;
  created_at: string;
}

export interface Task {
  id: string;
  project_id: string;
  resource_id?: string | null;
  title: string;
  status: "open" | "completed";
  completed_at: string | null;
  created_at: string;
}

export interface SqlTraceEntry {
  id: number;
  timestamp: string;
  method: string;
  path: string;
  status: number;
  principal: string;
  txMode: string;
  sql: string;
  sqlstate?: string;
  errorMessage?: string;
}

export class ApiRequestError extends Error {
  readonly status: number;
  readonly sqlstate?: string;
  readonly trace: SqlTraceEntry;

  constructor(message: string, status: number, trace: SqlTraceEntry, sqlstate?: string) {
    super(message);
    this.name = "ApiRequestError";
    this.status = status;
    this.sqlstate = sqlstate;
    this.trace = trace;
  }
}

const API_BASE = import.meta.env.VITE_API_BASE_URL ?? "";
let nextTraceId = 1;

async function request<T>(
  personaId: string,
  method: string,
  path: string,
  body?: unknown,
  onTrace?: (entry: SqlTraceEntry) => void
): Promise<T> {
  const response = await fetch(`${API_BASE}${path}`, {
    method,
    headers: {
      "Content-Type": "application/json",
      "X-Demo-User": personaId
    },
    body: body === undefined ? undefined : JSON.stringify(body)
  });

  const payload = response.status === 204 ? null : await response.json().catch(() => null);
  const detail = payload && typeof payload === "object" && "detail" in payload ? payload.detail : null;

  const sqlstate =
    detail && typeof detail === "object" && "sqlstate" in detail && typeof detail.sqlstate === "string"
      ? detail.sqlstate
      : undefined;

  const errorMessage =
    detail && typeof detail === "object" && "message" in detail && typeof detail.message === "string"
      ? detail.message
      : typeof detail === "string"
        ? detail
        : !response.ok
          ? `Request failed with HTTP ${response.status}`
          : undefined;

  const trace: SqlTraceEntry = {
    id: nextTraceId++,
    timestamp: new Date().toLocaleTimeString(),
    method,
    path,
    status: response.status,
    principal: response.headers.get("X-Ambit-Principal") ?? personaId,
    txMode: response.headers.get("X-Ambit-Tx") ?? "STATELESS (AUTOCOMMIT)",
    sql:
      response.headers.get("X-Ambit-SQL") ??
      (detail && typeof detail === "object" && "sql" in detail && typeof detail.sql === "string"
        ? detail.sql
        : "-- SQL trace header unavailable"),
    sqlstate,
    errorMessage
  };

  onTrace?.(trace);

  if (!response.ok) {
    throw new ApiRequestError(
      errorMessage ?? `Request failed with HTTP ${response.status}`,
      response.status,
      trace,
      sqlstate
    );
  }

  return payload as T;
}

export function listProjects(personaId: string, onTrace?: (entry: SqlTraceEntry) => void): Promise<Project[]> {
  return request<Project[]>(personaId, "GET", "/api/projects", undefined, onTrace);
}

export function listProjectTasks(
  personaId: string,
  projectId: string,
  onTrace?: (entry: SqlTraceEntry) => void
): Promise<Task[]> {
  return request<Task[]>(personaId, "GET", `/api/projects/${projectId}/tasks`, undefined, onTrace);
}

export function listVisibleTasks(personaId: string, onTrace?: (entry: SqlTraceEntry) => void): Promise<Task[]> {
  return request<Task[]>(personaId, "GET", "/api/tasks", undefined, onTrace);
}

export function createTask(
  personaId: string,
  projectId: string,
  title: string,
  onTrace?: (entry: SqlTraceEntry) => void
): Promise<Task> {
  return request<Task>(personaId, "POST", `/api/projects/${projectId}/tasks`, { title }, onTrace);
}

export function completeTask(
  personaId: string,
  taskId: string,
  onTrace?: (entry: SqlTraceEntry) => void
): Promise<Task> {
  return request<Task>(personaId, "PATCH", `/api/tasks/${taskId}/complete`, undefined, onTrace);
}

export function renameTask(
  personaId: string,
  taskId: string,
  title: string,
  onTrace?: (entry: SqlTraceEntry) => void
): Promise<Task> {
  return request<Task>(personaId, "PATCH", `/api/tasks/${taskId}`, { title }, onTrace);
}
