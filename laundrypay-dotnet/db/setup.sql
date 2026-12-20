-- LaundryPay: one-time local database setup.
-- Run as the PostgreSQL superuser (usually "postgres"). See docs/SETUP.md for the exact command per operating system.
--
-- Creates:
--   role      laundry   (password: laundry)   - what the app connects as; CREATEDB lets the test suite create its own database
--   database  laundrypay                      - the real local data
--
-- The tables themselves are created by the app on first start (EnsureCreated), so there is nothing else to run.
-- These credentials are for LOCAL DEVELOPMENT ONLY. Use a strong password anywhere else.

DO $$
BEGIN
  IF NOT EXISTS (SELECT FROM pg_roles WHERE rolname = 'laundry') THEN
    CREATE ROLE laundry LOGIN PASSWORD 'laundry' CREATEDB;
  END IF;
END
$$;

-- CREATE DATABASE cannot run inside a DO block, so use psql's \gexec to make it conditional.
SELECT 'CREATE DATABASE laundrypay OWNER laundry'
WHERE NOT EXISTS (SELECT FROM pg_database WHERE datname = 'laundrypay')
\gexec
