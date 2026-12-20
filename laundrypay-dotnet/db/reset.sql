-- DANGER: deletes ALL local LaundryPay data (the demo machines come back on next start).
-- Run as the PostgreSQL superuser:  psql -U postgres -f db/reset.sql
DROP DATABASE IF EXISTS laundrypay;
DROP DATABASE IF EXISTS laundrypay_test;
CREATE DATABASE laundrypay OWNER laundry;
