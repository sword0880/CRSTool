-- 由管理员在专用数据库执行一次。一套 crs_tasks 只允许一个 Worker 持有写会话。
BEGIN;
CREATE SCHEMA crs_tasks;
SET LOCAL search_path = crs_tasks;
CREATE TABLE schema_version(singleton boolean PRIMARY KEY CHECK(singleton), version integer NOT NULL);
CREATE TABLE task(
    plugin text NOT NULL, job text NOT NULL, name text NOT NULL, cron text NOT NULL, zone text NOT NULL,
    enabled boolean NOT NULL, revision bigint NOT NULL, reconcile integer NOT NULL CHECK(reconcile IN (0,1)),
    not_before text, failures integer NOT NULL DEFAULT 0, PRIMARY KEY(plugin,job));
CREATE TABLE task_vpn(
    plugin text NOT NULL, job text NOT NULL, node text NOT NULL, PRIMARY KEY(plugin,job),
    FOREIGN KEY(plugin,job) REFERENCES task(plugin,job) ON DELETE CASCADE);
CREATE TABLE execution(
    id text PRIMARY KEY, plugin text NOT NULL, job text NOT NULL, scheduled text NOT NULL,
    started text NOT NULL, ended text, result text NOT NULL, checkpoint text, attempt integer NOT NULL,
    rowid bigint GENERATED ALWAYS AS IDENTITY UNIQUE);
CREATE INDEX execution_latest ON execution(plugin,job,rowid DESC);
-- 最新摘要独立于历史保留上限。裁剪旧执行时不得丢失计划页面的最近结果。
CREATE TABLE task_latest(
    plugin text NOT NULL, job text NOT NULL, id text NOT NULL, started text NOT NULL,
    result text NOT NULL, PRIMARY KEY(plugin,job));
CREATE FUNCTION crs_tasks.refresh_latest() RETURNS trigger LANGUAGE plpgsql AS $$
BEGIN
    IF TG_OP = 'INSERT' THEN
        INSERT INTO crs_tasks.task_latest VALUES(NEW.plugin,NEW.job,NEW.id,NEW.started,NEW.result)
        ON CONFLICT(plugin,job) DO UPDATE SET id=excluded.id,started=excluded.started,result=excluded.result;
    ELSE
        UPDATE crs_tasks.task_latest SET result=NEW.result
            WHERE plugin=NEW.plugin AND job=NEW.job AND id=NEW.id;
    END IF;
    RETURN NEW;
END
$$;
CREATE TRIGGER task_latest_change AFTER INSERT OR UPDATE OF result ON execution
    FOR EACH ROW EXECUTE FUNCTION crs_tasks.refresh_latest();
CREATE TABLE execution_progress(
    execution text NOT NULL REFERENCES execution(id) ON DELETE CASCADE,
    sequence bigint NOT NULL, utc text NOT NULL, detail text NOT NULL, PRIMARY KEY(execution,sequence));
CREATE TABLE audit(
    id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY, utc text NOT NULL, sid text NOT NULL,
    request text NOT NULL, command text NOT NULL, result text NOT NULL);
CREATE TABLE command_request(
    request text PRIMARY KEY, sid text NOT NULL, command text NOT NULL, payload text NOT NULL,
    plugin text, job text, state text NOT NULL, code text NOT NULL, execution text, created text NOT NULL);
CREATE UNIQUE INDEX one_pending_manual ON command_request(plugin,job)
    WHERE command='RunNow' AND state IN ('Pending','Running');
CREATE TABLE task_failure_notice(
    id text PRIMARY KEY, plugin text NOT NULL, job text NOT NULL, result text NOT NULL,
    utc text NOT NULL, attempted text NOT NULL DEFAULT '[]', rowid bigint GENERATED ALWAYS AS IDENTITY UNIQUE);
-- 对账完成后由维护角色写入，运行角色只有 SELECT 权限。
CREATE TABLE storage_binding(
    singleton boolean PRIMARY KEY CHECK(singleton), binding uuid NOT NULL,
    scope text COLLATE "C" NOT NULL CHECK(scope <> ''));
INSERT INTO schema_version VALUES(true,1);
COMMIT;
