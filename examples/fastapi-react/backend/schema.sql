-- AmbitDB FastAPI + React Example Schema & Seed Data
-- Run as the PostgreSQL admin / superuser role (for example: psql -U postgres -d ambit_demo -f schema.sql).

CREATE EXTENSION IF NOT EXISTS pg_ambit;

CREATE SCHEMA IF NOT EXISTS app;

-- ---------------------------------------------------------------------------
-- 1. Resource hierarchy types: org -> project -> task
-- ---------------------------------------------------------------------------
INSERT INTO ambit.resource_types (id, allowed_parents) VALUES
    ('org',     '{}'),
    ('project', ARRAY['org']),
    ('task',    ARRAY['project'])
ON CONFLICT (id) DO NOTHING;

-- ---------------------------------------------------------------------------
-- 2. Permissions & roles
-- ---------------------------------------------------------------------------
INSERT INTO ambit.permissions (id, resource_type) VALUES
    ('org.read',      'org'),
    ('project.read',  'project'),
    ('project.write', 'project'),
    ('task.read',     'task'),
    ('task.create',   'task'),
    ('task.complete', 'task'),
    ('task.delete',   'task')
ON CONFLICT (id) DO NOTHING;

INSERT INTO ambit.roles (id, name) VALUES
    ('org_admin',      'Organization Admin'),
    ('project_member', 'Project Member'),
    ('task_guest',     'External Task Guest'),
    ('org_auditor',    'Read-Only Auditor')
ON CONFLICT (id) DO NOTHING;

INSERT INTO ambit.role_permissions (role_id, permission_id) VALUES
    -- Org Admin: full access to org, projects, and tasks
    ('org_admin',      'org.read'),
    ('org_admin',      'project.read'),
    ('org_admin',      'project.write'),
    ('org_admin',      'task.read'),
    ('org_admin',      'task.create'),
    ('org_admin',      'task.complete'),
    ('org_admin',      'task.delete'),
    -- Project Member: read project/tasks and complete tasks, cannot rename or create
    ('project_member', 'project.read'),
    ('project_member', 'task.read'),
    ('project_member', 'task.complete'),
    -- External Task Guest: read-only access on explicitly shared task rows
    ('task_guest',     'task.read'),
    -- Read-Only Auditor / Support: read-only visibility inside granted org
    ('org_auditor',    'org.read'),
    ('org_auditor',    'project.read'),
    ('org_auditor',    'task.read')
ON CONFLICT (role_id, permission_id) DO NOTHING;

-- ---------------------------------------------------------------------------
-- 3. Principals & PostgreSQL roles (delegate pool role + direct psql roles)
-- ---------------------------------------------------------------------------
INSERT INTO ambit.principals (id, principal_type, display_name) VALUES
    ('user:alex',    'user', 'Alex (Acme Org Admin)'),
    ('user:maya',    'user', 'Maya (Acme Launch Member)'),
    ('user:sam',     'user', 'Sam (External Guest)'),
    ('user:jordan',  'user', 'Jordan (Globex Org Admin)'),
    ('user:support', 'user', 'Support Engineer (Read-Only)'),
    ('user:auditor', 'user', 'Compliance Auditor (Direct psql)')
ON CONFLICT (id) DO NOTHING;

DO $$
BEGIN
    IF NOT EXISTS (SELECT 1 FROM pg_roles WHERE rolname = 'app_api') THEN
        CREATE ROLE app_api LOGIN;
    END IF;
    IF NOT EXISTS (SELECT 1 FROM pg_roles WHERE rolname = 'support_ro') THEN
        CREATE ROLE support_ro LOGIN;
    END IF;
    IF NOT EXISTS (SELECT 1 FROM pg_roles WHERE rolname = 'auditor_direct') THEN
        CREATE ROLE auditor_direct LOGIN;
    END IF;
END $$;

INSERT INTO ambit.db_roles (pg_role, mode, principal_id) VALUES
    -- Pooled FastAPI backend role: binds each transaction via SELECT ambit.set_principal(...)
    ('app_api',        'delegate', NULL),
    -- Direct psql roles: automatically bound to a fixed principal on login
    ('support_ro',     'direct',   'user:support'),
    ('auditor_direct', 'direct',   'user:auditor')
ON CONFLICT (pg_role) DO UPDATE
    SET mode         = EXCLUDED.mode,
        principal_id = EXCLUDED.principal_id;

-- ---------------------------------------------------------------------------
-- 4. Application tables
-- ---------------------------------------------------------------------------
CREATE TABLE app.organizations (
    id          uuid PRIMARY KEY DEFAULT gen_random_uuid(),
    resource_id text NOT NULL UNIQUE REFERENCES ambit.resources(id),
    name        text NOT NULL,
    created_at  timestamptz NOT NULL DEFAULT now()
);

CREATE TABLE app.projects (
    id          uuid PRIMARY KEY DEFAULT gen_random_uuid(),
    org_id      uuid NOT NULL REFERENCES app.organizations(id) ON DELETE CASCADE,
    resource_id text NOT NULL UNIQUE REFERENCES ambit.resources(id),
    name        text NOT NULL,
    description text NOT NULL DEFAULT '',
    created_at  timestamptz NOT NULL DEFAULT now()
);

CREATE TABLE app.tasks (
    id           uuid PRIMARY KEY DEFAULT gen_random_uuid(),
    project_id   uuid NOT NULL REFERENCES app.projects(id) ON DELETE CASCADE,
    resource_id  text UNIQUE REFERENCES ambit.resources(id),
    title        text NOT NULL,
    status       text NOT NULL DEFAULT 'open' CHECK (status IN ('open', 'completed')),
    completed_at timestamptz NULL,
    created_at   timestamptz NOT NULL DEFAULT now()
);

GRANT USAGE ON SCHEMA app TO app_api, support_ro, auditor_direct;
GRANT SELECT, INSERT, UPDATE, DELETE ON app.organizations, app.projects, app.tasks TO app_api;
GRANT SELECT ON app.organizations, app.projects, app.tasks TO support_ro;
GRANT SELECT, UPDATE ON app.organizations, app.projects, app.tasks TO auditor_direct;

-- ---------------------------------------------------------------------------
-- 5. Protect tables with row + column policies
-- ---------------------------------------------------------------------------
SELECT ambit.protect_table(
    p_table                     => 'app.organizations'::regclass,
    p_resource_type             => 'org',
    p_select_permission         => 'org.read',
    p_insert_permission         => NULL,
    p_delete_permission         => NULL,
    p_update_default_permission => NULL,
    p_resource_column           => 'resource_id',
    p_owns_resource             => true
);

SELECT ambit.protect_table(
    p_table                     => 'app.projects'::regclass,
    p_resource_type             => 'project',
    p_select_permission         => 'project.read',
    p_insert_permission         => 'project.write',
    p_delete_permission         => 'project.write',
    p_update_default_permission => 'project.write',
    p_resource_column           => 'resource_id',
    p_owns_resource             => true,
    p_parent_column             => 'org_id',
    p_parent_table              => 'app.organizations'::regclass
);

SELECT ambit.protect_table(
    p_table                     => 'app.tasks'::regclass,
    p_resource_type             => 'task',
    p_select_permission         => 'task.read',
    p_insert_permission         => 'task.create',
    p_delete_permission         => 'task.delete',
    p_update_default_permission => NULL,
    p_resource_column           => 'resource_id',
    p_owns_resource             => true,
    p_parent_column             => 'project_id',
    p_parent_table              => 'app.projects'::regclass
);

-- Column-level UPDATE policies on app.tasks:
-- Completing a task updates status/completed_at (task.complete).
-- Renaming a task updates title (project.write -> 42501 for Maya and Sam).
SELECT ambit.set_column_policy('app.tasks'::regclass, 'id',           'immutable');
SELECT ambit.set_column_policy('app.tasks'::regclass, 'resource_id',  'immutable');
SELECT ambit.set_column_policy('app.tasks'::regclass, 'created_at',   'immutable');
SELECT ambit.set_column_policy('app.tasks'::regclass, 'project_id',   'permission', 'project.write');
SELECT ambit.set_column_policy('app.tasks'::regclass, 'title',        'permission', 'project.write');
SELECT ambit.set_column_policy('app.tasks'::regclass, 'status',       'permission', 'task.complete');
SELECT ambit.set_column_policy('app.tasks'::regclass, 'completed_at', 'permission', 'task.complete');

-- ---------------------------------------------------------------------------
-- 6. Seed realistic multi-org hierarchy and data
-- ---------------------------------------------------------------------------
SELECT ambit.create_resource('org:acme',                 NULL,       'org',     'Acme Corp');
SELECT ambit.create_resource('project:acme-launch',      'org:acme', 'project', 'Launch');
SELECT ambit.create_resource('project:acme-billing',     'org:acme', 'project', 'Billing');

SELECT ambit.create_resource('org:globex',               NULL,         'org',     'Globex');
SELECT ambit.create_resource('project:globex-migration', 'org:globex', 'project', 'Migration');

INSERT INTO app.organizations (id, resource_id, name) VALUES
    ('11111111-1111-4111-8111-111111111111', 'org:acme',   'Acme Corp'),
    ('22222222-2222-4222-8222-222222222222', 'org:globex', 'Globex');

INSERT INTO app.projects (id, org_id, resource_id, name, description) VALUES
    (
        'aaaaaaaa-1111-4111-8111-111111111111',
        '11111111-1111-4111-8111-111111111111',
        'project:acme-launch',
        'Launch',
        'Public release milestones and launch assets'
    ),
    (
        'aaaaaaaa-2222-4222-8222-222222222222',
        '11111111-1111-4111-8111-111111111111',
        'project:acme-billing',
        'Billing',
        'Invoices, Stripe webhooks, and tax reconciliation'
    ),
    (
        'bbbbbbbb-1111-4111-8111-111111111111',
        '22222222-2222-4222-8222-222222222222',
        'project:globex-migration',
        'Migration',
        'Separate organization cluster cutover'
    );

-- Task rows auto-allocate their own ambit.resources entry under the parent project.
INSERT INTO app.tasks (id, project_id, title) VALUES
    (
        '10000000-0000-4000-8000-000000000001',
        'aaaaaaaa-1111-4111-8111-111111111111',
        'Finalize launch blog post'
    ),
    (
        '10000000-0000-4000-8000-000000000002',
        'aaaaaaaa-1111-4111-8111-111111111111',
        'Publish pricing page'
    ),
    (
        '10000000-0000-4000-8000-000000000003',
        'aaaaaaaa-2222-4222-8222-222222222222',
        'Reconcile Q4 invoices'
    ),
    (
        '20000000-0000-4000-8000-000000000001',
        'bbbbbbbb-1111-4111-8111-111111111111',
        'Cut over primary cluster'
    );

-- ---------------------------------------------------------------------------
-- 7. Grants
-- ---------------------------------------------------------------------------
INSERT INTO ambit.grants (subject_id, role_id, resource_id) VALUES
    ('user:alex',    'org_admin',      'org:acme'),
    ('user:maya',    'project_member', 'project:acme-launch'),
    ('user:jordan',  'org_admin',      'org:globex'),
    ('user:support', 'org_auditor',    'org:acme'),
    ('user:auditor', 'org_auditor',    'org:acme');

-- Share exactly one task in Launch with external guest Sam.
INSERT INTO ambit.grants (subject_id, role_id, resource_id)
SELECT 'user:sam', 'task_guest', resource_id
FROM app.tasks
WHERE id = '10000000-0000-4000-8000-000000000001';
