using Microsoft.Data.Sqlite;

namespace EmqxMonitor;

/// <summary>
/// SQLite 存储层（v2 server 版）：
///  - minute_stats:     每分钟客户端增量（核心表，排行榜数据底座），保留 30 天
///  - health_snapshots: 每分钟健康快照（宿主机 + EMQX），保留 30 天
///  - settings:         KEY-VALUE 配置（EMQX 地址 / API Key / 端口等），持久化
///  - admin_user:       管理员账号（PBKDF2 哈希）
/// 增量必须在客户端在线时算好落库——离线客户端会从 EMQX API 消失，事后无法补算。
/// </summary>
public class Database
{
    private readonly string _connStr;
    private readonly object _lock = new();

    /// <summary>数据保留时长（30 天）</summary>
    public static readonly TimeSpan Retention = TimeSpan.FromDays(30);

    /// <summary>schema 版本（PRAGMA user_version）。加字段/索引：版本 +1 并在 MigrateTo 加 ALTER</summary>
    private const int SchemaVersion = 2;

    public Database(string dbPath)
    {
        _connStr = $"Data Source={dbPath}";
        Init();
    }

    private void Init()
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            CREATE TABLE IF NOT EXISTS minute_stats (
                clientid    TEXT    NOT NULL,
                username    TEXT,
                uid         TEXT,               -- 用户编号(client_attrs.uid)
                ts          TEXT    NOT NULL,   -- 'yyyy-MM-dd HH:mm:00' 分钟级
                send_oct    INTEGER NOT NULL DEFAULT 0,
                recv_oct    INTEGER NOT NULL DEFAULT 0,
                send_msg    INTEGER NOT NULL DEFAULT 0,
                recv_msg    INTEGER NOT NULL DEFAULT 0,
                send_pkt    INTEGER NOT NULL DEFAULT 0,
                recv_pkt    INTEGER NOT NULL DEFAULT 0,
                ip_address  TEXT,
                reconnect   INTEGER NOT NULL DEFAULT 0,
                PRIMARY KEY (clientid, ts)
            );
            CREATE INDEX IF NOT EXISTS idx_min_ts ON minute_stats(ts);
            CREATE INDEX IF NOT EXISTS idx_min_user_ts ON minute_stats(username, ts);

            CREATE TABLE IF NOT EXISTS topic_stats (
                topic     TEXT    NOT NULL,
                username  TEXT,
                uid       TEXT,               -- 用户编号(client_attrs.uid)
                clientid  TEXT    NOT NULL,
                ts        TEXT    NOT NULL,   -- 'yyyy-MM-dd HH:mm:SS' 10秒粒度
                msg_count INTEGER NOT NULL DEFAULT 0,
                bytes     INTEGER NOT NULL DEFAULT 0,
                PRIMARY KEY (topic, clientid, ts)
            );
            CREATE INDEX IF NOT EXISTS idx_topic_ts ON topic_stats(ts);
            CREATE INDEX IF NOT EXISTS idx_topic_user_ts ON topic_stats(topic, username, ts);

            CREATE TABLE IF NOT EXISTS health_snapshots (
                ts                TEXT    PRIMARY KEY,   -- 'yyyy-MM-dd HH:mm:00'
                host_cpu_pct      REAL,
                host_mem_used_pct REAL,
                host_disk_used_pct REAL,
                host_net_recv_kbps REAL,
                host_net_send_kbps REAL,
                emqx_node         TEXT,
                emqx_cpu_pct      REAL,
                emqx_mem_used_pct REAL,
                emqx_connections  INTEGER,
                emqx_msg_rate     REAL,
                emqx_alarms       TEXT
            );

            CREATE TABLE IF NOT EXISTS settings (
                key   TEXT PRIMARY KEY,
                value TEXT NOT NULL
            );

            CREATE TABLE IF NOT EXISTS admin_user (
                id            INTEGER PRIMARY KEY CHECK (id = 1),
                username      TEXT    NOT NULL,
                password_hash TEXT    NOT NULL,   -- PBKDF2: iterations.salt_b64.hash_b64
                created_at    TEXT    NOT NULL
            );

            CREATE TABLE IF NOT EXISTS blacklist_audit (
                id         INTEGER PRIMARY KEY AUTOINCREMENT,
                action     TEXT    NOT NULL,      -- 'ban' | 'unban'
                as_type    TEXT    NOT NULL,      -- 粒度: username（预留 clientid/peerhost）
                who        TEXT    NOT NULL,      -- 呼号
                reason     TEXT,                  -- 拉黑原因
                until      TEXT,                  -- 到期 'yyyy-MM-dd HH:mm:ss'（NULL = 永久）
                operator   TEXT    NOT NULL,      -- 操作管理员
                created_at TEXT    NOT NULL       -- 操作时间 'yyyy-MM-dd HH:mm:ss'
            );
            CREATE INDEX IF NOT EXISTS idx_bl_who ON blacklist_audit(who, created_at);

            CREATE TABLE IF NOT EXISTS audit_packets (
                id            INTEGER PRIMARY KEY AUTOINCREMENT,
                ts            TEXT    NOT NULL,   -- 接收时间 'yyyy-MM-dd HH:mm:ss.SSS'
                topic         TEXT    NOT NULL,
                clientid      TEXT    NOT NULL,
                conn_callsign TEXT,               -- 连接身份 callsign（client_attrs.callsign）
                conn_uid      TEXT,               -- 连接身份 uid
                pkt_callsign  TEXT,               -- 包头声明呼号
                pkt_uid       TEXT,               -- 包头声明 UID
                verdict       TEXT    NOT NULL,   -- KICK / WARN / FAIL（PASS 不落库，由 topic_stats 聚合）
                len           INTEGER,
                frame_num     INTEGER,
                crc_ok        INTEGER,
                smeter        INTEGER,
                srv_uid       TEXT,
                pkt_ts        TEXT,               -- 包内 timestamp 原值（uint32 字符串）
                stream_begin  TEXT,
                ban               INTEGER NOT NULL DEFAULT 0, -- 是否触发自动拉黑
                root_fingerprint  TEXT,
                user_fingerprint  TEXT,
                event_id          TEXT
            );
            CREATE INDEX IF NOT EXISTS idx_audit_ts ON audit_packets(ts);
            CREATE INDEX IF NOT EXISTS idx_audit_verdict ON audit_packets(verdict, ts);
            """;
        cmd.ExecuteNonQuery();

        // ---- schema 迁移：user_version 逐版本升级。新表结构放基线 CREATE；
        //      老库缺列/新索引在 MigrateTo 里 ALTER（加字段 = SchemaVersion+1 + MigrateTo 加分支）----
        using (var migration = conn.BeginTransaction())
        {
            var ver = GetUserVersion(conn, migration);
            while (ver < SchemaVersion)
            {
                ver++;
                MigrateTo(conn, migration, ver);
                SetUserVersion(conn, migration, ver);
            }
            migration.Commit();
        }

        // WAL + 性能（单进程读写，NORMAL 足够安全）
        using var pragma = conn.CreateCommand();
        pragma.CommandText = "PRAGMA journal_mode=WAL; PRAGMA synchronous=NORMAL; PRAGMA busy_timeout=5000;";
        pragma.ExecuteNonQuery();
    }

    private static int GetUserVersion(SqliteConnection conn, SqliteTransaction migration)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = migration;
        cmd.CommandText = "PRAGMA user_version";
        return Convert.ToInt32(cmd.ExecuteScalar());
    }

    private static void SetUserVersion(SqliteConnection conn, SqliteTransaction migration, int v)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = migration;
        cmd.CommandText = $"PRAGMA user_version = {v}";
        cmd.ExecuteNonQuery();
    }

    /// <summary>逐版本迁移：case N 执行 v(N-1)→vN 的 ALTER（基线 v1 由 CREATE IF NOT EXISTS 保证，无需操作）</summary>
    private static void MigrateTo(SqliteConnection conn, SqliteTransaction migration, int version)
    {
        switch (version)
        {
            case 1:
                break;   // 基线
            case 2:
                using (var cmd = conn.CreateCommand())
                {
                    cmd.Transaction = migration;
                    cmd.CommandText = "PRAGMA table_info(audit_packets)";
                    var columns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    using (var reader = cmd.ExecuteReader())
                    {
                        while (reader.Read()) columns.Add(reader.GetString(1));
                    }
                    foreach (var name in new[] { "root_fingerprint", "user_fingerprint", "event_id" })
                    {
                        if (columns.Contains(name)) continue;
                        cmd.CommandText = $"ALTER TABLE audit_packets ADD COLUMN {name} TEXT";
                        cmd.ExecuteNonQuery();
                    }
                }
                break;
            default:
                throw new InvalidOperationException($"未知的 schema 版本: {version}");
        }
    }

    private SqliteConnection Open()
    {
        var conn = new SqliteConnection(_connStr);
        conn.Open();
        return conn;
    }

    // ---------------- settings ----------------

    public string? GetSetting(string key)
    {
        lock (_lock)
        {
            using var conn = Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT value FROM settings WHERE key = $k";
            cmd.Parameters.AddWithValue("$k", key);
            return cmd.ExecuteScalar() as string;
        }
    }

    public void SetSetting(string key, string value)
    {
        lock (_lock)
        {
            using var conn = Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO settings (key, value) VALUES ($k, $v)
                ON CONFLICT(key) DO UPDATE SET value = excluded.value
                """;
            cmd.Parameters.AddWithValue("$k", key);
            cmd.Parameters.AddWithValue("$v", value);
            cmd.ExecuteNonQuery();
        }
    }

    // ---------------- admin ----------------

    public bool HasAdmin() => GetAdmin() != null;

    public (string Username, string PasswordHash)? GetAdmin()
    {
        lock (_lock)
        {
            using var conn = Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT username, password_hash FROM admin_user WHERE id = 1";
            using var r = cmd.ExecuteReader();
            if (!r.Read()) return null;
            return (r.GetString(0), r.GetString(1));
        }
    }

    public void CreateAdmin(string username, string passwordHash)
    {
        lock (_lock)
        {
            using var conn = Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO admin_user (id, username, password_hash, created_at)
                VALUES (1, $u, $h, $t)
                ON CONFLICT(id) DO UPDATE SET username = excluded.username, password_hash = excluded.password_hash
                """;
            cmd.Parameters.AddWithValue("$u", username);
            cmd.Parameters.AddWithValue("$h", passwordHash);
            cmd.Parameters.AddWithValue("$t", DateTime.UtcNow.ToString("yyyy-MM-dd HH:mm:ss"));
            cmd.ExecuteNonQuery();
        }
    }

    // ---------------- minute_stats 写入 ----------------

    /// <summary>写入一批分钟增量行（单事务；同分钟重跑用 INSERT OR REPLACE 覆盖，避免双计）</summary>
    public void WriteMinuteStats(IEnumerable<MinuteStatRow> rows)
    {
        var list = rows.ToList();
        if (list.Count == 0) return;
        lock (_lock)
        {
            using var conn = Open();
            using var tx = conn.BeginTransaction();
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT OR REPLACE INTO minute_stats
                    (clientid, username, uid, ts, send_oct, recv_oct, send_msg, recv_msg,
                     send_pkt, recv_pkt, ip_address, reconnect)
                VALUES
                    ($cid, $user, $uid, $ts, $so, $ro, $sm, $rm, $sp, $rp, $ip, $rc)
                """;
            var p = new Dictionary<string, SqliteParameter>
            {
                ["$cid"] = cmd.Parameters.Add("$cid", SqliteType.Text),
                ["$user"] = cmd.Parameters.Add("$user", SqliteType.Text),
                ["$uid"] = cmd.Parameters.Add("$uid", SqliteType.Text),
                ["$ts"] = cmd.Parameters.Add("$ts", SqliteType.Text),
                ["$so"] = cmd.Parameters.Add("$so", SqliteType.Integer),
                ["$ro"] = cmd.Parameters.Add("$ro", SqliteType.Integer),
                ["$sm"] = cmd.Parameters.Add("$sm", SqliteType.Integer),
                ["$rm"] = cmd.Parameters.Add("$rm", SqliteType.Integer),
                ["$sp"] = cmd.Parameters.Add("$sp", SqliteType.Integer),
                ["$rp"] = cmd.Parameters.Add("$rp", SqliteType.Integer),
                ["$ip"] = cmd.Parameters.Add("$ip", SqliteType.Text),
                ["$rc"] = cmd.Parameters.Add("$rc", SqliteType.Integer),
            };
            foreach (var r in list)
            {
                p["$cid"].Value = r.ClientId;
                p["$user"].Value = (object?)r.Username ?? DBNull.Value;
                p["$uid"].Value = (object?)r.Uid ?? DBNull.Value;
                p["$ts"].Value = r.Ts;
                p["$so"].Value = r.SendOct;
                p["$ro"].Value = r.RecvOct;
                p["$sm"].Value = r.SendMsg;
                p["$rm"].Value = r.RecvMsg;
                p["$sp"].Value = r.SendPkt;
                p["$rp"].Value = r.RecvPkt;
                p["$ip"].Value = (object?)r.IpAddress ?? DBNull.Value;
                p["$rc"].Value = r.Reconnect ? 1 : 0;
                cmd.ExecuteNonQuery();
            }
            tx.Commit();
        }
    }

    // ---------------- health_snapshots 写入 ----------------

    public void WriteHealthSnapshot(HealthSnapshotRow h)
    {
        lock (_lock)
        {
            using var conn = Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT OR REPLACE INTO health_snapshots
                    (ts, host_cpu_pct, host_mem_used_pct, host_disk_used_pct,
                     host_net_recv_kbps, host_net_send_kbps,
                     emqx_node, emqx_cpu_pct, emqx_mem_used_pct,
                     emqx_connections, emqx_msg_rate, emqx_alarms)
                VALUES
                    ($ts, $hcp, $hmu, $hdu, $hnr, $hns, $en, $ec, $emu, $ecn, $emr, $ea)
                """;
            cmd.Parameters.AddWithValue("$ts", h.Ts);
            cmd.Parameters.AddWithValue("$hcp", (object?)h.HostCpuPct ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$hmu", (object?)h.HostMemUsedPct ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$hdu", (object?)h.HostDiskUsedPct ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$hnr", (object?)h.HostNetRecvKbps ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$hns", (object?)h.HostNetSendKbps ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$en", (object?)h.EmqxNode ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$ec", (object?)h.EmqxCpuPct ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$emu", (object?)h.EmqxMemUsedPct ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$ecn", (object?)h.EmqxConnections ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$emr", (object?)h.EmqxMsgRate ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$ea", (object?)h.EmqxAlarms ?? DBNull.Value);
            cmd.ExecuteNonQuery();
        }
    }

    // ---------------- 排行榜查询 ----------------

    /// <summary>时间段排行榜：按 呼号(或匿名clientid) 聚合，数据量从大到小</summary>
    public List<LeaderboardRow> QueryLeaderboard(string from, string to, string order, int limit = 100)
    {
        var orderCol = order switch
        {
            "msg" => "total_msg",
            "pkt" => "total_pkt",
            _ => "total_oct"
        };
        lock (_lock)
        {
            using var conn = Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = $"""
                SELECT COALESCE(username, clientid) AS name,
                       MIN(uid)              AS uid,
                       SUM(send_oct + recv_oct) AS total_oct,
                       SUM(send_msg + recv_msg) AS total_msg,
                       SUM(send_pkt + recv_pkt) AS total_pkt,
                       COUNT(DISTINCT clientid) AS device_count,
                       SUM(reconnect)           AS reconnect_count,
                       MAX(CASE WHEN username IS NOT NULL THEN 1 ELSE 0 END) AS has_username
                FROM minute_stats
                WHERE ts BETWEEN $from AND $to
                GROUP BY name
                ORDER BY {orderCol} DESC
                LIMIT $limit
                """;
            cmd.Parameters.AddWithValue("$from", from);
            cmd.Parameters.AddWithValue("$to", to);
            cmd.Parameters.AddWithValue("$limit", limit);
            var list = new List<LeaderboardRow>();
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                list.Add(new LeaderboardRow
                {
                    Name = r.GetString(0),
                    Uid = r.IsDBNull(1) ? null : r.GetString(1),
                    TotalOct = r.IsDBNull(2) ? 0 : r.GetInt64(2),
                    TotalMsg = r.IsDBNull(3) ? 0 : r.GetInt64(3),
                    TotalPkt = r.IsDBNull(4) ? 0 : r.GetInt64(4),
                    DeviceCount = r.IsDBNull(5) ? 0 : r.GetInt64(5),
                    ReconnectCount = r.IsDBNull(6) ? 0 : r.GetInt64(6),
                    IsAnonymous = r.IsDBNull(7) || r.GetInt64(7) == 0,
                });
            }
            return list;
        }
    }

    /// <summary>呼号/客户端明细：该 name 下每个 clientid 的分钟级聚合（排行榜数据底座）</summary>
    public List<ClientDetailRow> QueryClientDetail(string name, string from, string to)
    {
        lock (_lock)
        {
            using var conn = Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                SELECT clientid, uid, ts,
                       send_oct, recv_oct, send_msg, recv_msg, send_pkt, recv_pkt,
                       ip_address, reconnect
                FROM minute_stats
                WHERE ts BETWEEN $from AND $to
                  AND COALESCE(username, clientid) = $name
                ORDER BY clientid, ts
                """;
            cmd.Parameters.AddWithValue("$from", from);
            cmd.Parameters.AddWithValue("$to", to);
            cmd.Parameters.AddWithValue("$name", name);
            var list = new List<ClientDetailRow>();
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                list.Add(new ClientDetailRow
                {
                    ClientId = r.GetString(0),
                    Uid = r.IsDBNull(1) ? null : r.GetString(1),
                    Ts = r.GetString(2),
                    SendOct = r.GetInt64(3),
                    RecvOct = r.GetInt64(4),
                    SendMsg = r.GetInt64(5),
                    RecvMsg = r.GetInt64(6),
                    SendPkt = r.GetInt64(7),
                    RecvPkt = r.GetInt64(8),
                    IpAddress = r.IsDBNull(9) ? null : r.GetString(9),
                    Reconnect = r.GetInt64(10) != 0,
                });
            }
            return list;
        }
    }

    // ---------------- 健康查询 ----------------

    public List<HealthSnapshotRow> QueryHealth(string from, string to)
    {
        lock (_lock)
        {
            using var conn = Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                SELECT ts, host_cpu_pct, host_mem_used_pct, host_disk_used_pct,
                       host_net_recv_kbps, host_net_send_kbps,
                       emqx_node, emqx_cpu_pct, emqx_mem_used_pct,
                       emqx_connections, emqx_msg_rate, emqx_alarms
                FROM health_snapshots
                WHERE ts BETWEEN $from AND $to
                ORDER BY ts
                """;
            cmd.Parameters.AddWithValue("$from", from);
            cmd.Parameters.AddWithValue("$to", to);
            var rows = new List<HealthSnapshotRow>();
            using (var r = cmd.ExecuteReader())
            {
                while (r.Read())
                {
                    rows.Add(new HealthSnapshotRow
                    {
                        Ts = r.GetString(0),
                        HostCpuPct = r.IsDBNull(1) ? null : r.GetDouble(1),
                        HostMemUsedPct = r.IsDBNull(2) ? null : r.GetDouble(2),
                        HostDiskUsedPct = r.IsDBNull(3) ? null : r.GetDouble(3),
                        HostNetRecvKbps = r.IsDBNull(4) ? null : r.GetDouble(4),
                        HostNetSendKbps = r.IsDBNull(5) ? null : r.GetDouble(5),
                        EmqxNode = r.IsDBNull(6) ? null : r.GetString(6),
                        EmqxCpuPct = r.IsDBNull(7) ? null : r.GetDouble(7),
                        EmqxMemUsedPct = r.IsDBNull(8) ? null : r.GetDouble(8),
                        EmqxConnections = r.IsDBNull(9) ? null : r.GetInt64(9),
                        EmqxMsgRate = r.IsDBNull(10) ? null : r.GetDouble(10),
                        EmqxAlarms = r.IsDBNull(11) ? null : r.GetString(11),
                    });
                }
            }
            // 补零：完整分钟序列（断档时段填 null，前端画线断口而非压缩拼接）
            var fromDt = DateTime.ParseExact(from, "yyyy-MM-dd HH:mm:00", System.Globalization.CultureInfo.InvariantCulture);
            var toDt = DateTime.ParseExact(to, "yyyy-MM-dd HH:mm:00", System.Globalization.CultureInfo.InvariantCulture);
            var byTs = rows.ToDictionary(r => r.Ts);
            var result = new List<HealthSnapshotRow>();
            for (var t = fromDt; t <= toDt; t = t.AddMinutes(1))
            {
                var key = t.ToString("yyyy-MM-dd HH:mm:00");
                result.Add(byTs.TryGetValue(key, out var row) ? row : new HealthSnapshotRow { Ts = key });
            }
            return result;
        }
    }

    // ---------------- topic_stats（规则引擎消息事件聚合） ----------------

    /// <summary>写入一批主题统计行（UPSERT 累加：同一 (topic,clientid,ts) 的聚合批次合并）</summary>
    public void WriteTopicStats(IEnumerable<TopicStatRow> rows)
    {
        var list = rows.ToList();
        if (list.Count == 0) return;
        lock (_lock)
        {
            using var conn = Open();
            using var tx = conn.BeginTransaction();
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT INTO topic_stats (topic, username, uid, clientid, ts, msg_count, bytes)
                VALUES ($topic, $user, $uid, $cid, $ts, $msg, $bytes)
                ON CONFLICT(topic, clientid, ts) DO UPDATE SET
                    msg_count = msg_count + excluded.msg_count,
                    bytes = bytes + excluded.bytes
                """;
            var p = new Dictionary<string, SqliteParameter>
            {
                ["$topic"] = cmd.Parameters.Add("$topic", SqliteType.Text),
                ["$user"] = cmd.Parameters.Add("$user", SqliteType.Text),
                ["$uid"] = cmd.Parameters.Add("$uid", SqliteType.Text),
                ["$cid"] = cmd.Parameters.Add("$cid", SqliteType.Text),
                ["$ts"] = cmd.Parameters.Add("$ts", SqliteType.Text),
                ["$msg"] = cmd.Parameters.Add("$msg", SqliteType.Integer),
                ["$bytes"] = cmd.Parameters.Add("$bytes", SqliteType.Integer),
            };
            foreach (var r in list)
            {
                p["$topic"].Value = r.Topic;
                p["$user"].Value = (object?)r.Username ?? DBNull.Value;
                p["$uid"].Value = (object?)r.Uid ?? DBNull.Value;
                p["$cid"].Value = r.ClientId;
                p["$ts"].Value = r.Ts;
                p["$msg"].Value = r.MsgCount;
                p["$bytes"].Value = r.Bytes;
                cmd.ExecuteNonQuery();
            }
            tx.Commit();
        }
    }

    /// <summary>主题统计排行榜：按 呼号(或匿名clientid) 聚合，消息数/字节数从大到小</summary>
    public List<TopicLeaderboardRow> QueryTopicLeaderboard(string topic, string from, string to, string order, int limit = 100)
    {
        var orderCol = order == "bytes" ? "total_bytes" : "total_msg";
        lock (_lock)
        {
            using var conn = Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = $"""
                SELECT COALESCE(username, clientid) AS name,
                       MIN(uid)          AS uid,
                       SUM(msg_count) AS total_msg,
                       SUM(bytes)     AS total_bytes,
                       COUNT(DISTINCT clientid) AS device_count,
                       MAX(CASE WHEN username IS NOT NULL THEN 1 ELSE 0 END) AS has_username
                FROM topic_stats
                WHERE ts BETWEEN $from AND $to
                  AND (topic = $topic OR topic LIKE $topic || '/%')
                GROUP BY name
                ORDER BY {orderCol} DESC
                LIMIT $limit
                """;
            cmd.Parameters.AddWithValue("$from", from);
            cmd.Parameters.AddWithValue("$to", to);
            cmd.Parameters.AddWithValue("$topic", topic);
            cmd.Parameters.AddWithValue("$limit", limit);
            var list = new List<TopicLeaderboardRow>();
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                list.Add(new TopicLeaderboardRow
                {
                    Name = r.GetString(0),
                    Uid = r.IsDBNull(1) ? null : r.GetString(1),
                    TotalMsg = r.IsDBNull(2) ? 0 : r.GetInt64(2),
                    TotalBytes = r.IsDBNull(3) ? 0 : r.GetInt64(3),
                    DeviceCount = r.IsDBNull(4) ? 0 : r.GetInt64(4),
                    IsAnonymous = r.IsDBNull(5) || r.GetInt64(5) == 0,
                });
            }
            return list;
        }
    }

    /// <summary>主题统计明细：某呼号下每个 clientid 的分钟级聚合（含实际 topic）</summary>
    public List<TopicDetailRow> QueryTopicDetail(string topic, string name, string from, string to)
    {
        lock (_lock)
        {
            using var conn = Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                SELECT topic, clientid, uid, ts, msg_count, bytes
                FROM topic_stats
                WHERE ts BETWEEN $from AND $to
                  AND (topic = $topic OR topic LIKE $topic || '/%')
                  AND COALESCE(username, clientid) = $name
                ORDER BY clientid, ts
                """;
            cmd.Parameters.AddWithValue("$from", from);
            cmd.Parameters.AddWithValue("$to", to);
            cmd.Parameters.AddWithValue("$topic", topic);
            cmd.Parameters.AddWithValue("$name", name);
            var list = new List<TopicDetailRow>();
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                list.Add(new TopicDetailRow
                {
                    Topic = r.GetString(0),
                    ClientId = r.GetString(1),
                    Uid = r.IsDBNull(2) ? null : r.GetString(2),
                    Ts = r.GetString(3),
                    MsgCount = r.GetInt64(4),
                    Bytes = r.GetInt64(5),
                });
            }
            return list;
        }
    }

    /// <summary>主题时间轴：按桶聚合（1m 原始分钟 / 5m / 1h），含该桶内去重发言人数 + 每桶发包 Top8 呼号明细</summary>
    public List<TopicTimelineRow> QueryTopicTimeline(string topic, string from, string to, string bucket)
    {
        // 桶表达式（ts 格式 yyyy-MM-dd HH:mm:ss，10 秒粒度；旧数据分钟级 SS=00 兼容）
        var bucketExpr = bucket switch
        {
            "10s" => "ts",
            "1m" => "substr(ts,1,16) || ':00'",
            "5m" => "substr(ts,1,14) || printf('%02d', CAST(substr(ts,15,2) AS INTEGER)/5*5) || ':00'",
            "1h" => "substr(ts,1,13) || ':00:00'",
            _ => "ts"
        };
        lock (_lock)
        {
            using var conn = Open();

            // 1) 每桶总量 + 去重人数
            var totals = new Dictionary<string, (long Msg, long Bytes, long Users)>();
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = $"""
                    SELECT {bucketExpr} AS bucket_ts,
                           SUM(msg_count) AS total_msg,
                           SUM(bytes)     AS total_bytes,
                           COUNT(DISTINCT COALESCE(username, clientid)) AS user_count
                    FROM topic_stats
                    WHERE ts BETWEEN $from AND $to
                      AND (topic = $topic OR topic LIKE $topic || '/%')
                    GROUP BY bucket_ts
                    ORDER BY bucket_ts
                    """;
                cmd.Parameters.AddWithValue("$from", from);
                cmd.Parameters.AddWithValue("$to", to);
                cmd.Parameters.AddWithValue("$topic", topic);
                using var r = cmd.ExecuteReader();
                while (r.Read())
                    totals[r.GetString(0)] = (r.GetInt64(1), r.GetInt64(2), r.GetInt64(3));
            }

            // 2) 每桶发包 Top8 呼号明细（窗口函数，SQL 层截断行数）
            var topUsers = new Dictionary<string, List<TopicUserStat>>();
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = $"""
                    SELECT * FROM (
                        SELECT {bucketExpr} AS bucket_ts,
                               COALESCE(username, clientid) AS name,
                               MAX(uid) AS uid,
                               SUM(msg_count) AS msg,
                               ROW_NUMBER() OVER (
                                   PARTITION BY {bucketExpr}
                                   ORDER BY SUM(msg_count) DESC, COALESCE(username, clientid)
                               ) AS rn
                        FROM topic_stats
                        WHERE ts BETWEEN $from AND $to
                          AND (topic = $topic OR topic LIKE $topic || '/%')
                        GROUP BY {bucketExpr}, COALESCE(username, clientid)
                    ) WHERE rn <= 8
                    ORDER BY bucket_ts, rn
                    """;
                cmd.Parameters.AddWithValue("$from", from);
                cmd.Parameters.AddWithValue("$to", to);
                cmd.Parameters.AddWithValue("$topic", topic);
                using var r = cmd.ExecuteReader();
                while (r.Read())
                {
                    var ts = r.GetString(0);
                    if (!topUsers.TryGetValue(ts, out var list))
                        topUsers[ts] = list = new List<TopicUserStat>();
                    list.Add(new TopicUserStat { Name = r.GetString(1), Uid = r.IsDBNull(2) ? null : r.GetString(2), Msg = r.GetInt64(3) });
                }
            }

            // 3) 补零：生成完整时间序列（起点对齐桶边界，无数据的桶填 0）
            //    时间轴必须诚实——空时段显示 0，而不是压缩拼接
            var fromDt = DateTime.ParseExact(from, "yyyy-MM-dd HH:mm:00", System.Globalization.CultureInfo.InvariantCulture);
            var toDt = DateTime.ParseExact(to, "yyyy-MM-dd HH:mm:00", System.Globalization.CultureInfo.InvariantCulture);
            var step = bucket switch
            {
                "10s" => TimeSpan.FromSeconds(10),
                "5m" => TimeSpan.FromMinutes(5),
                "1h" => TimeSpan.FromHours(1),
                _ => TimeSpan.FromMinutes(1)
            };
            // 起点对齐桶边界（5m 对齐 5 的倍数分钟，1h 对齐整点，10s 对齐 10 秒）
            DateTime start = bucket switch
            {
                "5m" => new DateTime(fromDt.Year, fromDt.Month, fromDt.Day, fromDt.Hour, fromDt.Minute / 5 * 5, 0),
                "1h" => new DateTime(fromDt.Year, fromDt.Month, fromDt.Day, fromDt.Hour, 0, 0),
                "10s" => new DateTime(fromDt.Year, fromDt.Month, fromDt.Day, fromDt.Hour, fromDt.Minute, fromDt.Second / 10 * 10),
                _ => fromDt
            };
            var tsFormat = bucket == "10s" ? "yyyy-MM-dd HH:mm:ss" : "yyyy-MM-dd HH:mm:00";
            var result = new List<TopicTimelineRow>();
            for (var t = start; t <= toDt; t = t.Add(step))
            {
                var key = t.ToString(tsFormat);
                result.Add(totals.TryGetValue(key, out var tv)
                    ? new TopicTimelineRow
                    {
                        Ts = key,
                        MsgCount = tv.Msg,
                        Bytes = tv.Bytes,
                        UserCount = tv.Users,
                        TopUsers = topUsers.TryGetValue(key, out var u) ? u : [],
                    }
                    : new TopicTimelineRow { Ts = key, MsgCount = 0, Bytes = 0, UserCount = 0, TopUsers = [] });
            }
            return result;
        }
    }

    // ---------------- 黑名单审计 ----------------

    /// <summary>追加一条黑名单操作流水（ban / unban）</summary>
    public void AddBlacklistEvent(string action, string asType, string who, string? reason, string? until, string operatorName, DateTime at)
    {
        lock (_lock)
        {
            using var conn = Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO blacklist_audit (action, as_type, who, reason, until, operator, created_at)
                VALUES ($a, $t, $w, $r, $u, $o, $c)
                """;
            cmd.Parameters.AddWithValue("$a", action);
            cmd.Parameters.AddWithValue("$t", asType);
            cmd.Parameters.AddWithValue("$w", who);
            cmd.Parameters.AddWithValue("$r", (object?)reason ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$u", (object?)until ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$o", operatorName);
            cmd.Parameters.AddWithValue("$c", at.ToString("yyyy-MM-dd HH:mm:ss"));
            cmd.ExecuteNonQuery();
        }
    }

    /// <summary>
    /// 当前生效黑名单（本地推导）：每个呼号最新一条操作是 ban、未被解封、且未到期。
    /// 纯本地推导 → 排行榜标记不依赖 EMQX 连通性；EMQX 侧 banned 列表才是权威执行。
    /// </summary>
    public List<BlacklistActiveRow> QueryActiveBlacklist(DateTime now)
    {
        var cutoff = now.ToString("yyyy-MM-dd HH:mm:ss");
        lock (_lock)
        {
            using var conn = Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                SELECT who, reason, until, operator, created_at FROM (
                    SELECT who, action, reason, until, operator, created_at,
                           ROW_NUMBER() OVER (PARTITION BY who ORDER BY created_at DESC, id DESC) AS rn
                    FROM blacklist_audit
                ) WHERE rn = 1 AND action = 'ban' AND (until IS NULL OR until > $cutoff)
                ORDER BY created_at DESC
                """;
            cmd.Parameters.AddWithValue("$cutoff", cutoff);
            var list = new List<BlacklistActiveRow>();
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                list.Add(new BlacklistActiveRow
                {
                    Who = r.GetString(0),
                    Reason = r.IsDBNull(1) ? null : r.GetString(1),
                    Until = r.IsDBNull(2) ? null : r.GetString(2),
                    Operator = r.GetString(3),
                    CreatedAt = r.GetString(4),
                });
            }
            return list;
        }
    }

    /// <summary>黑名单全部操作流水（倒序）</summary>
    public List<BlacklistHistoryRow> QueryBlacklistHistory(int limit = 200)
    {
        lock (_lock)
        {
            using var conn = Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                SELECT action, as_type, who, reason, until, operator, created_at
                FROM blacklist_audit
                ORDER BY created_at DESC, id DESC
                LIMIT $n
                """;
            cmd.Parameters.AddWithValue("$n", limit);
            var list = new List<BlacklistHistoryRow>();
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                list.Add(new BlacklistHistoryRow
                {
                    Action = r.GetString(0),
                    AsType = r.GetString(1),
                    Who = r.GetString(2),
                    Reason = r.IsDBNull(3) ? null : r.GetString(3),
                    Until = r.IsDBNull(4) ? null : r.GetString(4),
                    Operator = r.GetString(5),
                    CreatedAt = r.GetString(6),
                });
            }
            return list;
        }
    }

    // ---------------- 包头审计（身份控制） ----------------

    /// <summary>写入一条包头审计事件（仅异常：KICK/WARN/FAIL；PASS 由 topic_stats 聚合）</summary>
    public void WriteAuditPacket(AuditPacketRow r)
    {
        lock (_lock)
        {
            using var conn = Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO audit_packets
                    (ts, topic, clientid, conn_callsign, conn_uid, pkt_callsign, pkt_uid,
                     verdict, len, frame_num, crc_ok, smeter, srv_uid, pkt_ts, stream_begin, ban,
                     root_fingerprint, user_fingerprint, event_id)
                VALUES
                    ($ts, $topic, $cid, $cc, $cu, $pc, $pu,
                     $v, $len, $fn, $crc, $smt, $su, $pts, $sb, $ban, $root, $user, $event)
                """;
            cmd.Parameters.AddWithValue("$ts", r.Ts);
            cmd.Parameters.AddWithValue("$topic", r.Topic);
            cmd.Parameters.AddWithValue("$cid", r.ClientId);
            cmd.Parameters.AddWithValue("$cc", (object?)r.ConnCallsign ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$cu", (object?)r.ConnUid ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$pc", (object?)r.PktCallsign ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$pu", (object?)r.PktUid ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$v", r.Verdict);
            cmd.Parameters.AddWithValue("$len", (object?)r.Len ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$fn", (object?)r.FrameNum ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$crc", (object?)r.CrcOk ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$smt", (object?)r.Smeter ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$su", (object?)r.SrvUid ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$pts", (object?)r.PktTs ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$sb", (object?)r.StreamBegin ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$ban", r.Ban ? 1 : 0);
            cmd.Parameters.AddWithValue("$root", (object?)r.RootFingerprint ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$user", (object?)r.UserFingerprint ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$event", (object?)r.EventId ?? DBNull.Value);
            cmd.ExecuteNonQuery();
        }
    }

    /// <summary>查询包头审计事件（倒序；verdict 为空 = 全部异常类型）</summary>
    public List<AuditPacketRow> QueryAuditPackets(string from, string to, string? verdict, int limit = 200)
    {
        lock (_lock)
        {
            using var conn = Open();
            using var cmd = conn.CreateCommand();
            var sql = """
                SELECT ts, topic, clientid, conn_callsign, conn_uid, pkt_callsign, pkt_uid,
                       verdict, len, frame_num, crc_ok, smeter, srv_uid, pkt_ts, stream_begin, ban,
                       root_fingerprint, user_fingerprint, event_id
                FROM audit_packets
                WHERE ts BETWEEN $from AND $to
                """;
            if (!string.IsNullOrEmpty(verdict))
                sql += " AND verdict = $v";
            sql += " ORDER BY id DESC LIMIT $n";
            cmd.CommandText = sql;
            cmd.Parameters.AddWithValue("$from", from);
            cmd.Parameters.AddWithValue("$to", to);
            if (!string.IsNullOrEmpty(verdict))
                cmd.Parameters.AddWithValue("$v", verdict);
            cmd.Parameters.AddWithValue("$n", limit);
            var list = new List<AuditPacketRow>();
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                list.Add(new AuditPacketRow
                {
                    Ts = r.GetString(0),
                    Topic = r.GetString(1),
                    ClientId = r.GetString(2),
                    ConnCallsign = r.IsDBNull(3) ? null : r.GetString(3),
                    ConnUid = r.IsDBNull(4) ? null : r.GetString(4),
                    PktCallsign = r.IsDBNull(5) ? null : r.GetString(5),
                    PktUid = r.IsDBNull(6) ? null : r.GetString(6),
                    Verdict = r.GetString(7),
                    Len = r.IsDBNull(8) ? null : r.GetInt64(8),
                    FrameNum = r.IsDBNull(9) ? null : r.GetInt64(9),
                    CrcOk = r.IsDBNull(10) ? null : r.GetInt64(10) != 0,
                    Smeter = r.IsDBNull(11) ? null : r.GetInt64(11),
                    SrvUid = r.IsDBNull(12) ? null : r.GetString(12),
                    PktTs = r.IsDBNull(13) ? null : r.GetString(13),
                    StreamBegin = r.IsDBNull(14) ? null : r.GetString(14),
                    Ban = r.GetInt64(15) != 0,
                    RootFingerprint = r.IsDBNull(16) ? null : r.GetString(16),
                    UserFingerprint = r.IsDBNull(17) ? null : r.GetString(17),
                    EventId = r.IsDBNull(18) ? null : r.GetString(18),
                });
            }
            return list;
        }
    }

    /// <summary>审计事件计数（状态栏用：按 verdict 分组）</summary>
    public Dictionary<string, long> CountAuditVerdicts(string from, string to)
    {
        lock (_lock)
        {
            using var conn = Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                SELECT verdict, COUNT(*) FROM audit_packets
                WHERE ts BETWEEN $from AND $to
                GROUP BY verdict
                """;
            cmd.Parameters.AddWithValue("$from", from);
            cmd.Parameters.AddWithValue("$to", to);
            var map = new Dictionary<string, long>();
            using var r = cmd.ExecuteReader();
            while (r.Read())
                map[r.GetString(0)] = r.GetInt64(1);
            return map;
        }
    }

    // ---------------- 数据管理 ----------------

    /// <summary>统计各表行数</summary>
    public (long Minutes, long Topics, long Health, long Audit) CountRows()
    {
        lock (_lock)
        {
            using var conn = Open();
            long Count(string t)
            {
                using var cmd = conn.CreateCommand();
                cmd.CommandText = $"SELECT COUNT(*) FROM {t}";
                return (long)(cmd.ExecuteScalar() ?? 0);
            }
            return (Count("minute_stats"), Count("topic_stats"), Count("health_snapshots"), Count("audit_packets"));
        }
    }

    /// <summary>清空全部统计数据（保留 settings / admin_user）</summary>
    public (long Minutes, long Topics, long Health, long Audit) ClearAllData()
    {
        lock (_lock)
        {
            using var conn = Open();
            long Del(string t)
            {
                using var cmd = conn.CreateCommand();
                cmd.CommandText = $"DELETE FROM {t}";
                return cmd.ExecuteNonQuery();
            }
            return (Del("minute_stats"), Del("topic_stats"), Del("health_snapshots"), Del("audit_packets"));
        }
    }

    /// <summary>完全重置：清空全部表（统计 + 配置 + 管理员），恢复到首次安装状态</summary>
    public void ClearAll() => ClearAll(null);

    internal void ClearAll((string Key, string Value)? retainedSetting)
    {
        lock (_lock)
        {
            using var conn = Open();
            using var transaction = conn.BeginTransaction();
            foreach (var t in new[] { "minute_stats", "topic_stats", "health_snapshots", "settings", "admin_user", "blacklist_audit", "audit_packets" })
            {
                using var cmd = conn.CreateCommand();
                cmd.Transaction = transaction;
                cmd.CommandText = $"DELETE FROM {t}";
                cmd.ExecuteNonQuery();
            }
            if (retainedSetting is { } setting)
            {
                using var cmd = conn.CreateCommand();
                cmd.Transaction = transaction;
                cmd.CommandText = "INSERT INTO settings (key, value) VALUES ($key, $value)";
                cmd.Parameters.AddWithValue("$key", setting.Key);
                cmd.Parameters.AddWithValue("$value", setting.Value);
                cmd.ExecuteNonQuery();
            }
            transaction.Commit();
        }
    }

    // ---------------- 过期清理 ----------------

    /// <summary>删除 30 天前的增量与健康数据（分批删除，避免长事务锁库）</summary>
    public void CleanupExpired(DateTime now)
    {
        var cutoff = now.Add(-Retention).ToString("yyyy-MM-dd HH:mm:00");
        lock (_lock)
        {
            using var conn = Open();
            foreach (var table in new[] { "minute_stats", "health_snapshots", "topic_stats", "audit_packets" })
            {
                // 分批删：每批 20000 行，直到删不动
                // 注意：SQLite 默认不支持 DELETE ... LIMIT（语法错误），必须用 rowid 子查询分批
                for (var i = 0; i < 200; i++)
                {
                    using var cmd = conn.CreateCommand();
                    cmd.CommandText = $"DELETE FROM {table} WHERE rowid IN (SELECT rowid FROM {table} WHERE ts < $cutoff LIMIT 20000)";
                    cmd.Parameters.AddWithValue("$cutoff", cutoff);
                    var affected = cmd.ExecuteNonQuery();
                    if (affected == 0) break;
                }
            }
        }
    }
}

/// <summary>主题时间轴行（桶级：总量 + Top 呼号明细）</summary>
public class TopicTimelineRow
{
    public string Ts { get; init; } = "";
    public long MsgCount { get; init; }
    public long Bytes { get; init; }
    public long UserCount { get; init; }
    public List<TopicUserStat> TopUsers { get; init; } = [];
}

/// <summary>时间轴桶内单个呼号的发包量</summary>
public class TopicUserStat
{
    public string Name { get; init; } = "";
    public string? Uid { get; init; }
    public long Msg { get; init; }
}

/// <summary>主题统计行（规则引擎消息事件按 topic+clientid+分钟聚合）</summary>
public class TopicStatRow
{
    public required string Topic { get; init; }
    public string? Username { get; init; }
    public string? Uid { get; init; }
    public required string ClientId { get; init; }
    public required string Ts { get; init; }
    public long MsgCount { get; init; }
    public long Bytes { get; init; }
}

/// <summary>主题统计排行榜行</summary>
public class TopicLeaderboardRow
{
    public string Name { get; init; } = "";
    public string? Uid { get; init; }
    public long TotalMsg { get; init; }
    public long TotalBytes { get; init; }
    public long DeviceCount { get; init; }
    /// <summary>true = 该行是匿名客户端（无 username，显示的是 clientid 兜底）</summary>
    public bool IsAnonymous { get; init; }
}

/// <summary>主题统计明细行</summary>
public class TopicDetailRow
{
    public string Topic { get; init; } = "";
    public string ClientId { get; init; } = "";
    public string? Uid { get; init; }
    public string Ts { get; init; } = "";
    public long MsgCount { get; init; }
    public long Bytes { get; init; }
}

/// <summary>分钟增量行</summary>
public class MinuteStatRow
{
    public required string ClientId { get; init; }
    public string? Username { get; init; }
    public string? Uid { get; init; }
    public required string Ts { get; init; }          // 'yyyy-MM-dd HH:mm:00'
    public long SendOct { get; init; }
    public long RecvOct { get; init; }
    public long SendMsg { get; init; }
    public long RecvMsg { get; init; }
    public long SendPkt { get; init; }
    public long RecvPkt { get; init; }
    public string? IpAddress { get; init; }
    public bool Reconnect { get; init; }
}

/// <summary>健康快照行</summary>
public class HealthSnapshotRow
{
    public required string Ts { get; init; }
    public double? HostCpuPct { get; init; }
    public double? HostMemUsedPct { get; init; }
    public double? HostDiskUsedPct { get; init; }
    public double? HostNetRecvKbps { get; init; }
    public double? HostNetSendKbps { get; init; }
    public string? EmqxNode { get; init; }
    public double? EmqxCpuPct { get; init; }
    public double? EmqxMemUsedPct { get; init; }
    public long? EmqxConnections { get; init; }
    public double? EmqxMsgRate { get; init; }
    public string? EmqxAlarms { get; init; }
}

/// <summary>排行榜行</summary>
public class LeaderboardRow
{
    public string Name { get; init; } = "";
    public string? Uid { get; init; }
    public long TotalOct { get; init; }
    public long TotalMsg { get; init; }
    public long TotalPkt { get; init; }
    public long DeviceCount { get; init; }
    public long ReconnectCount { get; init; }
    /// <summary>true = 该行是匿名客户端（无 username，显示的是 clientid 兜底）</summary>
    public bool IsAnonymous { get; init; }
}

/// <summary>黑名单当前生效行（本地推导）</summary>
public class BlacklistActiveRow
{
    public string Who { get; init; } = "";
    public string? Reason { get; init; }
    public string? Until { get; init; }     // null = 永久
    public string Operator { get; init; } = "";
    public string CreatedAt { get; init; } = "";
}

/// <summary>黑名单操作流水行</summary>
public class BlacklistHistoryRow
{
    public string Action { get; init; } = "";   // 'ban' | 'unban'
    public string AsType { get; init; } = "";
    public string Who { get; init; } = "";
    public string? Reason { get; init; }
    public string? Until { get; init; }
    public string Operator { get; init; } = "";
    public string CreatedAt { get; init; } = "";
}

/// <summary>包头审计事件行（身份控制）</summary>
public class AuditPacketRow
{
    public string Ts { get; init; } = "";
    public string Topic { get; init; } = "";
    public string ClientId { get; init; } = "";
    public string? ConnCallsign { get; init; }
    public string? ConnUid { get; init; }
    public string? PktCallsign { get; init; }
    public string? PktUid { get; init; }
    public string Verdict { get; init; } = "";   // KICK / WARN / FAIL
    public long? Len { get; init; }
    public long? FrameNum { get; init; }
    public bool? CrcOk { get; init; }
    public long? Smeter { get; init; }
    public string? SrvUid { get; init; }
    public string? PktTs { get; init; }
    public string? StreamBegin { get; init; }
    public bool Ban { get; init; }
    public string? RootFingerprint { get; init; }
    public string? UserFingerprint { get; init; }
    public string? EventId { get; init; }
}

/// <summary>呼号明细行</summary>
public class ClientDetailRow
{
    public string ClientId { get; init; } = "";
    public string? Uid { get; init; }
    public string Ts { get; init; } = "";
    public long SendOct { get; init; }
    public long RecvOct { get; init; }
    public long SendMsg { get; init; }
    public long RecvMsg { get; init; }
    public long SendPkt { get; init; }
    public long RecvPkt { get; init; }
    public string? IpAddress { get; init; }
    public bool Reconnect { get; init; }
}
