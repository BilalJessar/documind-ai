\set ON_ERROR_STOP on
\getenv app_password DOCUMIND_DB_PASSWORD
CREATE EXTENSION IF NOT EXISTS vector;
CREATE ROLE documind_app LOGIN PASSWORD :'app_password';
GRANT CONNECT ON DATABASE documind TO documind_app;
GRANT USAGE, CREATE ON SCHEMA public TO documind_app;
