// Plain fetch() calls against stock PostgREST with Authorization: Bearer <jwt>.
// Zero AmbitDB-specific client SDKs: PostgreSQL + pg_ambit enforce every row, column, and action rule.

export const REST_URL = (import.meta.env.VITE_REST_URL || "http://localhost:3000").replace(/\/+$/, "");

export interface Tenant {
  id: number;
  resource_id: string;
  name: string;
}

export interface TenantMember {
  id: number;
  tenant_id: number;
  user_id: string;
  email: string;
  display_name: string;
}

export interface TodoList {
  id: number;
  tenant_id: number;
  resource_id: string;
  title: string;
  created_by: string;
}

export interface TodoItem {
  id: number;
  list_id: number;
  resource_id: string;
  title: string;
  completed: boolean;
  completed_by: string | null;
}

export interface ListMember {
  subject_id: string;
  role_id: string;
}

export type CapabilityMap = Record<string, Set<string>>;

async function rest<T>(token: string, path: string, init: RequestInit = {}): Promise<T> {
  const res = await fetch(`${REST_URL}${path}`, {
    ...init,
    headers: {
      Authorization: `Bearer ${token}`,
      "Content-Type": "application/json",
      Prefer: "return=representation",
      ...(init.headers || {}),
    },
  });
  const text = await res.text();
  if (!res.ok) {
    let msg = text;
    try {
      const err = JSON.parse(text);
      msg = err.message || err.error || text;
    } catch { /* raw text */ }
    throw new Error(`HTTP ${res.status}: ${msg}`);
  }
  return text ? (JSON.parse(text) as T) : (undefined as T);
}

export const db = {
  tenants: (t: string) => rest<Tenant[]>(t, "/tenants?order=id.asc"),
  teammates: (t: string, tenantId: number) =>
    rest<TenantMember[]>(t, `/tenant_members?tenant_id=eq.${tenantId}&order=display_name.asc`),
  lists: (t: string, tenantId: number) =>
    rest<TodoList[]>(t, `/todo_lists?tenant_id=eq.${tenantId}&order=id.desc`),
  createList: (t: string, tenant_id: number, title: string) =>
    rest<TodoList[]>(t, "/todo_lists", { method: "POST", body: JSON.stringify({ tenant_id, title }) }),
  deleteList: (t: string, id: number) =>
    rest<void>(t, `/todo_lists?id=eq.${id}`, { method: "DELETE" }),
  items: (t: string, listId: number) =>
    rest<TodoItem[]>(t, `/todo_items?list_id=eq.${listId}&order=id.asc`),
  createItem: (t: string, list_id: number, title: string) =>
    rest<TodoItem[]>(t, "/todo_items", { method: "POST", body: JSON.stringify({ list_id, title }) }),
  deleteItem: (t: string, id: number) =>
    rest<void>(t, `/todo_items?id=eq.${id}`, { method: "DELETE" }),
  async capabilities(t: string, permissions: string[], resource_ids: string[]): Promise<CapabilityMap> {
    if (resource_ids.length === 0) return {};
    const rows = await rest<{ permission: string; resource_id: string; allowed: boolean }[]>(
      t,
      "/rpc/can_batch",
      { method: "POST", body: JSON.stringify({ permissions, resource_ids }) }
    );
    const map: CapabilityMap = {};
    for (const r of rows) {
      if (r.allowed) (map[r.resource_id] ??= new Set()).add(r.permission);
    }
    return map;
  },
  runAction: <T = unknown>(t: string, action_key: string, payload: Record<string, unknown>) =>
    rest<T>(t, "/rpc/run_action", { method: "POST", body: JSON.stringify({ action_key, payload }) }),
};
