using System.Text.RegularExpressions;

namespace CRS.Storage.Native;

/// <summary>仅处理仓储中使用的语法。绑定值不参与转换，未支持的 PRAGMA 直接报错。</summary>
internal static class PostgresDialect
{
    internal const string Bootstrap = """
        CREATE TABLE crs_meta(id integer PRIMARY KEY CHECK(id=1), format integer NOT NULL,
            binding text NOT NULL, application_id bigint NOT NULL DEFAULT 0, user_version bigint NOT NULL DEFAULT 0,
            revision bigint NOT NULL DEFAULT 0);
        CREATE FUNCTION crs_changed() RETURNS trigger LANGUAGE plpgsql AS $$
            BEGIN UPDATE crs_meta SET revision=revision+1 WHERE id=1; RETURN NULL; END $$;
        CREATE VIEW crs_catalog AS
            SELECT CASE c.relkind WHEN 'r' THEN 'table' WHEN 'i' THEN 'index' WHEN 'v' THEN 'view' END AS type,
                c.relname::text AS name, coalesce(t.relname,c.relname)::text AS tbl_name
            FROM pg_class c LEFT JOIN pg_index i ON i.indexrelid=c.oid LEFT JOIN pg_class t ON t.oid=i.indrelid
            WHERE c.relnamespace=current_schema()::regnamespace AND c.relkind IN ('r','i','v')
                AND c.relname NOT LIKE 'crs_%';
        CREATE FUNCTION crs_julian(input text) RETURNS double precision LANGUAGE sql STABLE STRICT
            AS $$ SELECT extract(epoch FROM input::timestamptz)::double precision/86400+2440587.5 $$;
        CREATE FUNCTION crs_valid(input text) RETURNS boolean LANGUAGE sql IMMUTABLE STRICT
            AS $$ SELECT input IS JSON $$;
        CREATE FUNCTION typeof(input bigint) RETURNS text LANGUAGE sql IMMUTABLE STRICT
            AS $$ SELECT 'integer'::text $$;
        CREATE FUNCTION pragma_table_info(input text) RETURNS TABLE(name text,type text,"notnull" bigint,pk bigint)
            LANGUAGE sql STABLE STRICT AS $$
            SELECT a.attname::text,CASE a.atttypid
                    WHEN 'bigint'::regtype THEN 'INTEGER' WHEN 'bytea'::regtype THEN 'BLOB'
                    ELSE format_type(a.atttypid,a.atttypmod) END,
                a.attnotnull::integer::bigint,coalesce(array_position(p.conkey,a.attnum),0)::bigint
            FROM pg_attribute a LEFT JOIN pg_constraint p ON p.conrelid=a.attrelid AND p.contype='p'
            WHERE a.attrelid=to_regclass(input) AND a.attnum>0 AND NOT a.attisdropped AND a.attname<>'rowid'
            ORDER BY a.attnum $$;
        CREATE FUNCTION pragma_foreign_key_list(input text) RETURNS TABLE("from" text,"table" text,"to" text)
            LANGUAGE sql STABLE STRICT AS $$
            SELECT a.attname::text,r.relname::text,b.attname::text FROM pg_constraint k
            JOIN pg_class r ON r.oid=k.confrelid AND r.relnamespace=current_schema()::regnamespace
            CROSS JOIN LATERAL unnest(k.conkey,k.confkey) AS pair(src,dst)
            JOIN pg_attribute a ON a.attrelid=k.conrelid AND a.attnum=pair.src
            JOIN pg_attribute b ON b.attrelid=k.confrelid AND b.attnum=pair.dst
            WHERE k.conrelid=to_regclass(input) AND k.contype='f' AND k.convalidated $$;
        CREATE FUNCTION crs_json(input text, path text) RETURNS text LANGUAGE sql IMMUTABLE STRICT
            AS $$ SELECT input::json #>> string_to_array(substr(path,3),'.') $$;
        CREATE FUNCTION crs_number(input text, path text) RETURNS bigint LANGUAGE sql IMMUTABLE STRICT
            AS $$ SELECT CASE v WHEN 'true' THEN 1 WHEN 'false' THEN 0 ELSE v::bigint END FROM crs_json(input,path) v $$;
        CREATE FUNCTION crs_array_length(input text) RETURNS bigint LANGUAGE sql IMMUTABLE STRICT
            AS $$ SELECT json_array_length(input::json)::bigint $$;
        CREATE FUNCTION crs_array_length(input text, path text) RETURNS bigint LANGUAGE sql IMMUTABLE STRICT
            AS $$ SELECT crs_array_length(crs_json(input,path)) $$;
        CREATE FUNCTION crs_each(input text) RETURNS TABLE(value text) LANGUAGE sql IMMUTABLE STRICT
            AS $$ SELECT json_array_elements_text(input::json) $$;
        CREATE FUNCTION crs_tree(input text) RETURNS TABLE(key text,value text) LANGUAGE sql IMMUTABLE STRICT
            AS $$ SELECT kv->>'key',kv->>'value' FROM jsonb_path_query(input::jsonb,
                'strict $.** ? (@.type() == "object").keyvalue()') kv $$;
        """;

    private static readonly Regex Literal = new(@"'(?:''|[^'])*'", RegexOptions.Compiled);
    private static readonly Regex Statements = new(@"^\s*PRAGMA\s+(\w+)(?:\s*=\s*(\S+))?\s*$",RegexOptions.IgnoreCase);
    private static readonly HashSet<string> Ordinals = new(StringComparer.OrdinalIgnoreCase)
    {
        "authors","securities","opinions","lead_stocks","author_timeline","original_page_checks",
        "equity_account_review_audit","equity_direction_review","nt_etf_report_search",
        "evidence_integrity_event","nt_southbound_net_capture","performance_documents"
    };

    internal static string Translate(string sql,string area,int affected)
    {
        var literals = new List<string>();
        var masked = Literal.Replace(sql, m => { literals.Add(m.Value); return "~"+(literals.Count-1)+"~"; });
        var commands = masked.Split(';',StringSplitOptions.TrimEntries|StringSplitOptions.RemoveEmptyEntries);
        var result = string.Join(";\n",commands.Select(ConvertStatement));
        return Regex.Replace(result,@"~(\d+)~", m=>literals[int.Parse(m.Groups[1].Value)]);

        string ConvertStatement(string statement)
        {
            var pragma=Statements.Match(statement);
            if(pragma.Success)
            {
                var name=pragma.Groups[1].Value.ToLowerInvariant();
                var value=pragma.Groups[2].Value;
                if(name is "user_version" or "application_id")
                {
                    if(value.Length==0) return $"SELECT {name} FROM crs_meta WHERE id=1";
                    return $"UPDATE crs_meta SET {name}={int.Parse(value)} WHERE id=1";
                }
                return name switch
                {
                    "page_count" => "SELECT COALESCE(sum(pg_total_relation_size(oid)),0)::bigint FROM pg_class WHERE relnamespace=current_schema()::regnamespace AND relkind='r'",
                    "page_size" => "SELECT 1::bigint",
                    "busy_timeout" or "synchronous" or "foreign_keys" or "cache_size" or "journal_mode" or "query_only" => "SELECT 1",
                    _ => throw new NotSupportedException("未登记的存储指令。")
                };
            }
            const RegexOptions flags=RegexOptions.IgnoreCase|RegexOptions.CultureInvariant;
            if (area=="national" && Regex.IsMatch(statement,@"DROP TRIGGER IF EXISTS watchlist_(insert|update)_limit$",flags))
                return statement+" ON watchlist_membership";
            string Replace(string pattern,string replacement)=>Regex.Replace(statement,pattern,replacement,flags);
            statement=Replace(@"\$(\w+)", "@$1");
            statement=Replace(@"\bLIMIT\s+(-1\b|@\w+)","LIMIT NULLIF($1,-1)");
            statement=Replace(@"\bsqlite_(?:master|schema)\b","crs_catalog");
            statement=Replace(@"\bchanges\(\)",affected.ToString());
            statement=Replace(@"\bINTEGER\s+PRIMARY\s+KEY\s+AUTOINCREMENT\b","BIGINT GENERATED BY DEFAULT AS IDENTITY PRIMARY KEY");
            statement=Replace(@"\bINTEGER\b","BIGINT");
            statement=Replace(@"\bCREATE TABLE reviews\(id BIGINT PRIMARY KEY","CREATE TABLE reviews(id BIGINT GENERATED BY DEFAULT AS IDENTITY PRIMARY KEY");
            statement=Replace(@"CAST\(([^()]+|json_extract\([^()]+\)) AS BLOB\)","convert_to($1,'UTF8')");
            statement=Replace(@"\bBLOB\b","BYTEA");
            statement=Replace(@"\bCOLLATE BINARY\b",@"COLLATE ""C""");
            if (area=="national" && statement.Contains("equity_auto_page",StringComparison.OrdinalIgnoreCase))
                statement=Replace(@"(?<![@\w])window\b","\"window\"");
            if (area=="national") statement=Replace(@"(INSERT INTO (worker_sync_cursor|market_activity_cursor)\b.*)max\(checked_through,excluded.checked_through\)",
                "$1greatest($2.checked_through,excluded.checked_through)");
            statement=Replace(@"\bstrftime\(~\d+~,~\d+~\)","to_char(current_timestamp AT TIME ZONE 'UTC','YYYY-MM-DD\"T\"HH24:MI:SS.MS\"Z\"')");
            statement=Replace(@"\bjulianday\(","crs_julian(");
            statement=Replace(@"\binstr\(","strpos(");
            statement=Replace(@"\bjson_valid\(","crs_valid(");
            statement=Replace(@"\bjson_array_length\(","crs_array_length(");
            statement=Replace(@"\bjson_each\(","crs_each(");
            statement=Replace(@"\bjson_tree\(","crs_tree(");
            statement=Regex.Replace(statement,@"json_extract\(([\w.]+),\s*~(\d+)~\)",m=>
            {
                var path=literals[int.Parse(m.Groups[2].Value)];
                var numeric=path is "'$.active'" or "'$.archived'" or "'$.priority'" or "'$.stance'" or "'$.attribution'"
                    or "'$.OpeningZero'" or "'$.ScopeConfirmed'" or "'$.IsReplayable'" or "'$.Provisional'" or "'$.InputRecoveryMode'";
                return (numeric?"crs_number":"crs_json")+m.Value["json_extract".Length..];
            },flags);
            statement=Replace(@"\bIS\s+(1\b|@\w+)","IS NOT DISTINCT FROM $1");
            statement=Replace(@"(@\w+)\s+IS\s+(NOT\s+)?NULL","CAST($1 AS text) IS $2NULL");
            statement=Replace(@"\bMAX\(([\w.@]+),\s*([\w.@]+)\)","greatest($1,$2)");
            statement=Replace(@"\bMIN\(([\w.@]+),\s*([\w.@]+)\)","least($1,$2)");
            if (area=="national") statement=Replace(@"SET revision=revision\+1,origin=", "SET revision=etf_configuration_version.revision+1,origin=");
            if (area=="watch") statement=Replace(@"WHERE cookie<>excluded.cookie","WHERE login_session.cookie<>excluded.cookie");
            statement=Replace(@"\bCREATE VIEW IF NOT EXISTS\b","CREATE OR REPLACE VIEW");
            if(Regex.IsMatch(statement,@"^INSERT OR IGNORE\b",flags))
                statement=Replace(@"^INSERT OR IGNORE\b","INSERT")+" ON CONFLICT DO NOTHING";
            var table=Regex.Match(statement,@"^CREATE TABLE (?:IF NOT EXISTS )?(\w+)\s*\(",flags);
            if(table.Success && Ordinals.Contains(table.Groups[1].Value))
                statement = statement.Insert(statement.LastIndexOf(')'),",rowid BIGINT GENERATED BY DEFAULT AS IDENTITY");
            return statement;
        }
    }
}
