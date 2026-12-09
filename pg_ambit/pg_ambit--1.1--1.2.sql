-- pg_ambit 1.1 -> 1.2 extension upgrade script
-- Adds GiST sorted bulk-build support (FUNCTION 11: sortsupport) and custom
-- restriction selectivity estimator for public.@>(ambit.ambit_key, ambit.ambit_query).

CREATE OR REPLACE FUNCTION ambit_sys.key_matches_restrict(internal, oid, internal, integer)
RETURNS double precision
AS 'MODULE_PATHNAME', 'ambit_key_matches_restrict'
LANGUAGE C STABLE STRICT;

REVOKE ALL ON FUNCTION ambit_sys.key_matches_restrict(internal, oid, internal, integer) FROM PUBLIC;

ALTER OPERATOR public.@> (ambit.ambit_key, ambit.ambit_query)
    SET (RESTRICT = ambit_sys.key_matches_restrict);

CREATE OR REPLACE FUNCTION ambit_sys.gist_sortsupport(internal)
RETURNS void
AS 'MODULE_PATHNAME', 'ambit_gist_sortsupport'
LANGUAGE C IMMUTABLE STRICT;

REVOKE ALL ON FUNCTION ambit_sys.gist_sortsupport(internal) FROM PUBLIC;

CREATE OR REPLACE FUNCTION ambit_sys.is_refreshing_keys()
RETURNS boolean
AS 'MODULE_PATHNAME', 'ambit_is_refreshing_keys_sql'
LANGUAGE C VOLATILE;

REVOKE ALL ON FUNCTION ambit_sys.is_refreshing_keys() FROM PUBLIC;

DO $$
BEGIN
    IF NOT EXISTS (
        SELECT 1
        FROM pg_catalog.pg_amproc p
        JOIN pg_catalog.pg_opfamily f ON f.oid = p.amprocfamily
        JOIN pg_catalog.pg_namespace n ON n.oid = f.opfnamespace
        WHERE n.nspname = 'ambit'
          AND f.opfname = 'ambit_key_ops'
          AND p.amprocnum = 11
    ) THEN
        ALTER OPERATOR FAMILY ambit.ambit_key_ops USING gist
            ADD FUNCTION 11 (ambit.ambit_key, ambit.ambit_key) ambit_sys.gist_sortsupport(internal);
    END IF;
END;
$$;
