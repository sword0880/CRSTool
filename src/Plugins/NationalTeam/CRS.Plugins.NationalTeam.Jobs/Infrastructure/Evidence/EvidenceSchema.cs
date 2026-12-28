// 公开研究库的来源、质量问题及完整性事件表初始化，供各领域在同一存储会话中引用。
using System.Globalization;
using System.IO;
using Microsoft.Data.Sqlite;
using CRS.Plugins.NationalTeamWatch.Application;
using CRS.Plugins.NationalTeamWatch.Domain;
namespace CRS.Plugins.NationalTeamWatch.Infrastructure;

internal static class EvidenceSchema
{
    public static void Initialize(IMarketRepositorySession session)=>session.Execute("""
            CREATE TABLE IF NOT EXISTS source_fetch(fetch_id TEXT PRIMARY KEY,provider TEXT NOT NULL,retrieved_utc TEXT NOT NULL,source_published_utc TEXT,source_url TEXT NOT NULL,sha256 TEXT NOT NULL,original_sha256 TEXT NOT NULL,status TEXT NOT NULL,parser_version TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS quality_issue(id TEXT PRIMARY KEY,rule_id TEXT NOT NULL,rule_version TEXT NOT NULL,target_id TEXT NOT NULL,severity TEXT NOT NULL,status TEXT NOT NULL,evidence_id TEXT NOT NULL,reviewer TEXT,decision_time TEXT);
            CREATE INDEX IF NOT EXISTS ix_quality_evidence_rule_status ON quality_issue(evidence_id,rule_id,status);
            CREATE TABLE IF NOT EXISTS evidence_integrity_event(id TEXT PRIMARY KEY,fetch_id TEXT NOT NULL,event TEXT NOT NULL,checked_at TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS daily_market_storage(id INTEGER PRIMARY KEY CHECK(id=1),enabled_at TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS structured_market_fetch(fetch_id TEXT PRIMARY KEY REFERENCES source_fetch(fetch_id),verified_at TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS retired_market_payload(hash TEXT PRIMARY KEY);
            """);

    // 视图依赖各模块的表，在所有模块迁移成功后再建立。
    public static void InitializeRetention(IMarketRepositorySession session)=>session.Execute("""
            CREATE VIEW IF NOT EXISTS worker_retained_raw_hash_v1 AS
                SELECT f.sha256 AS hash FROM source_fetch f WHERE NOT EXISTS(SELECT 1 FROM structured_market_fetch s WHERE s.fetch_id=f.fetch_id)
                UNION SELECT f.original_sha256 FROM source_fetch f WHERE NOT EXISTS(SELECT 1 FROM structured_market_fetch s WHERE s.fetch_id=f.fetch_id)
                UNION SELECT j.value FROM nt_southbound_net_capture s,json_tree(s.manifest) j WHERE j.key='Hash'
                UNION SELECT j.value FROM nt_breadth_archive b,json_tree(b.proof_json) j WHERE j.key IN ('OriginalHash','NormalizedHash')
                UNION SELECT j.value FROM market_cycle_source_approval_event a,json_tree(a.approval_json) j WHERE lower(j.key)='termsevidencehash'
                UNION SELECT original_hash FROM equity_auto_document WHERE original_hash IS NOT NULL
                UNION SELECT extract_hash FROM equity_auto_document WHERE extract_hash IS NOT NULL;
            """);
}
