-- AmbitDB v0.6.0 (pg_ambit 1.3) FastAPI + React Example Schema & Seed Data
-- Track 1 — Stateless Backend Mode:
--   • Single normal PostgreSQL DATABASE_URL pool (zero RLS policies, zero set_principal, zero delegate roles)
--   • Normal CREATE INDEX declarations automatically mirrored into Subtree-Aware Sort+Bloom GiST indexes
--   • Automatic C-level group membership expansion (ambit.add_group_member + ambit.grant_role)

CREATE EXTENSION IF NOT EXISTS pg_ambit;

CREATE SCHEMA IF NOT EXISTS app;

-- ---------------------------------------------------------------------------
-- 1. Resource hierarchy types: org -> project -> task
-- ---------------------------------------------------------------------------
SELECT ambit.define_resource_type('org',     '{}'::text[]);
SELECT ambit.define_resource_type('project', ARRAY['org']);
SELECT ambit.define_resource_type('task',    ARRAY['project']);

-- ---------------------------------------------------------------------------
-- 2. Roles & permissions
-- ---------------------------------------------------------------------------
SELECT ambit.define_role(
    'org_admin',
    ARRAY[
        'org.read',
        'org.manage_access',
        'project.read',
        'project.write',
        'task.read',
        'task.create',
        'task.complete',
        'task.delete'
    ],
    'Organization Admin'
);

SELECT ambit.define_role(
    'project_member',
    ARRAY['project.read', 'task.read', 'task.complete'],
    'Project Member'
);

SELECT ambit.define_role(
    'task_guest',
    ARRAY['task.read'],
    'External Task Guest'
);

-- ---------------------------------------------------------------------------
-- 3. Application tables + normal PostgreSQL B-tree indexes
-- ---------------------------------------------------------------------------
CREATE TABLE IF NOT EXISTS app.organizations (
    id          uuid PRIMARY KEY DEFAULT gen_random_uuid(),
    resource_id text NOT NULL UNIQUE REFERENCES ambit.resources(id),
    name        text NOT NULL,
    created_at  timestamptz NOT NULL DEFAULT now()
);

CREATE TABLE IF NOT EXISTS app.projects (
    id          uuid PRIMARY KEY DEFAULT gen_random_uuid(),
    org_id      uuid NOT NULL REFERENCES app.organizations(id) ON DELETE CASCADE,
    resource_id text NOT NULL UNIQUE REFERENCES ambit.resources(id),
    name        text NOT NULL,
    description text NOT NULL DEFAULT '',
    created_at  timestamptz NOT NULL DEFAULT now()
);

CREATE TABLE IF NOT EXISTS app.tasks (
    id           uuid PRIMARY KEY DEFAULT gen_random_uuid(),
    project_id   uuid NOT NULL REFERENCES app.projects(id) ON DELETE CASCADE,
    resource_id  text UNIQUE REFERENCES ambit.resources(id),
    title        text NOT NULL,
    status       text NOT NULL DEFAULT 'open' CHECK (status IN ('open', 'completed')),
    completed_at timestamptz NULL,
    created_at   timestamptz NOT NULL DEFAULT now()
);

-- Standard PostgreSQL B-tree indexes (automatically mirrored into single-copy
-- Subtree-Aware Sort+Bloom ambit_ckey_ops GiST indexes by ambit.index_table below):
CREATE INDEX IF NOT EXISTS idx_app_projects_name         ON app.projects (name, id);
CREATE INDEX IF NOT EXISTS idx_app_tasks_created         ON app.tasks (created_at, id);
CREATE INDEX IF NOT EXISTS idx_app_tasks_project_created ON app.tasks (project_id, created_at, id);
CREATE INDEX IF NOT EXISTS idx_app_tasks_status_created  ON app.tasks (status, created_at, id);

-- ---------------------------------------------------------------------------
-- 4. Register Track 1 resource tables via ambit.index_table (ZERO RLS!)
-- ---------------------------------------------------------------------------
SELECT ambit.index_table(
    p_table           => 'app.organizations'::regclass,
    p_resource_column => 'resource_id',
    p_resource_type   => 'org',
    p_owns_resource   => false
);

SELECT ambit.index_table(
    p_table           => 'app.projects'::regclass,
    p_resource_column => 'resource_id',
    p_resource_type   => 'project',
    p_owns_resource   => false,
    p_parent_column   => 'org_id',
    p_parent_table    => 'app.organizations'::regclass
);

SELECT ambit.index_table(
    p_table           => 'app.tasks'::regclass,
    p_resource_column => 'resource_id',
    p_resource_type   => 'task',
    p_owns_resource   => true,
    p_parent_column   => 'project_id',
    p_parent_table    => 'app.projects'::regclass
);

-- ---------------------------------------------------------------------------
-- 5. Seed multi-org hierarchy and domain rows
-- ---------------------------------------------------------------------------
SELECT ambit.ensure_resource('org:acme',                 'org',     NULL,       'Acme Corp');
SELECT ambit.ensure_resource('project:acme-launch',      'project', 'org:acme', 'Launch');
SELECT ambit.ensure_resource('project:acme-billing',     'project', 'org:acme', 'Billing');

SELECT ambit.ensure_resource('org:globex',               'org',     NULL,         'Globex');
SELECT ambit.ensure_resource('project:globex-migration', 'project', 'org:globex', 'Migration');

INSERT INTO app.organizations (id, resource_id, name) VALUES
    ('11111111-1111-4111-8111-111111111111', 'org:acme',   'Acme Corp'),
    ('22222222-2222-4222-8222-222222222222', 'org:globex', 'Globex')
ON CONFLICT (id) DO NOTHING;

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
    )
ON CONFLICT (id) DO NOTHING;

-- Task rows auto-allocate their own ambit.resources node under the parent project (owns_resource => true).
INSERT INTO app.tasks (id, project_id, title, created_at) VALUES
    (
        '10000000-0000-4000-8000-000000000001',
        'aaaaaaaa-1111-4111-8111-111111111111',
        'Finalize launch blog post',
        TIMESTAMPTZ '2026-09-01T09:00:00Z'
    ),
    (
        '10000000-0000-4000-8000-000000000002',
        'aaaaaaaa-1111-4111-8111-111111111111',
        'Publish pricing page',
        TIMESTAMPTZ '2026-09-01T09:05:00Z'
    ),
    (
        '10000000-0000-4000-8000-000000000003',
        'aaaaaaaa-2222-4222-8222-222222222222',
        'Reconcile Q4 invoices',
        TIMESTAMPTZ '2026-09-01T09:10:00Z'
    ),
    (
        '20000000-0000-4000-8000-000000000001',
        'bbbbbbbb-1111-4111-8111-111111111111',
        'Cut over primary cluster',
        TIMESTAMPTZ '2026-09-01T09:15:00Z'
    )
ON CONFLICT (id) DO NOTHING;

-- ---------------------------------------------------------------------------
-- 6. Group memberships & role grants (auto-registers principals on demand)
-- ---------------------------------------------------------------------------
-- Alex & Jordan hold direct org_admin grants on their respective organizations:
SELECT ambit.grant_role('user:alex',   'org_admin', 'org:acme');
SELECT ambit.grant_role('user:jordan', 'org_admin', 'org:globex');

-- Maya inherits project_member on project:acme-launch via squad group grp:acme-launch-squad:
SELECT ambit.add_group_member('grp:acme-launch-squad', 'user:maya');
SELECT ambit.grant_role('grp:acme-launch-squad', 'project_member', 'project:acme-launch');

-- Share exactly one task in Launch directly with external guest Sam:
SELECT ambit.grant_role('user:sam', 'task_guest', t.resource_id)
FROM app.tasks t
WHERE t.id = '10000000-0000-4000-8000-000000000001';

ANALYZE app.organizations;
ANALYZE app.projects;
ANALYZE app.tasks;
ANALYZE ambit.resources;
ANALYZE ambit.grants;
