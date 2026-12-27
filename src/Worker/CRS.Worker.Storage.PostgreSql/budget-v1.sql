-- 由数据库管理员一次性执行。Worker 无需建表或修改结构的权限。
BEGIN;
CREATE SCHEMA crs_budget;
CREATE TABLE crs_budget.schema_version (
    singleton boolean PRIMARY KEY CHECK (singleton),
    version integer NOT NULL
);
CREATE TABLE crs_budget.source_budget (
    scope text COLLATE "C" NOT NULL CHECK (scope <> ''),
    source text COLLATE "C" NOT NULL CHECK (source <> ''),
    next_ticks bigint NOT NULL CHECK (next_ticks BETWEEN 0 AND 3155378975999999999),
    blocked_ticks bigint NOT NULL CHECK (blocked_ticks BETWEEN 0 AND 3155378975999999999),
    failures integer NOT NULL CHECK (failures BETWEEN 0 AND 16),
    PRIMARY KEY (scope, source)
);
INSERT INTO crs_budget.schema_version VALUES (true, 1);
COMMIT;
