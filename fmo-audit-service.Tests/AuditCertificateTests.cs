using System.Buffers.Binary;
using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace EmqxMonitor.Tests;

public sealed class AuditCertificateTests : IDisposable
{
    private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("fas-audit-cert-");
    private const string Timestamp = "2026-01-02 03:04:05.000";
    private const string Root = "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA";
    private const string User = "BBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBE";

    [Fact]
    public void Online_broker_attributes_preserve_valid_fingerprints_and_ignore_non_strings()
    {
        var client = JsonSerializer.Deserialize<EmqxClientInfo>($$"""
            {"client_attrs": {
                "uid":42,"fmo_root_fingerprint":"{{Root}}",
                "fmo_user_fingerprint":1000000000000000000000000000000000000000000
            }
            }
            """);
        Assert.NotNull(client);
        Assert.Equal("42", client.Uid);
        var online = JsonSerializer.SerializeToElement(client, JsonSerializerOptions.Web);
        Assert.Equal(Root, online.GetProperty("rootFingerprint").GetString());
        Assert.Null(online.GetProperty("userFingerprint").GetString());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Migrates_v1_audit_without_replacing_records_or_existing_columns(bool partiallyMigrated)
    {
        var path = Path.Combine(_directory.FullName, "audit.db");
        using var conn = new SqliteConnection($"Data Source={path};Pooling=False");
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            CREATE TABLE audit_packets (
                id INTEGER PRIMARY KEY AUTOINCREMENT, ts TEXT NOT NULL, topic TEXT NOT NULL, clientid TEXT NOT NULL,
                conn_callsign TEXT, conn_uid TEXT, pkt_callsign TEXT, pkt_uid TEXT, verdict TEXT NOT NULL,
                len INTEGER, frame_num INTEGER, crc_ok INTEGER, smeter INTEGER, srv_uid TEXT, pkt_ts TEXT,
                stream_begin TEXT, ban INTEGER NOT NULL DEFAULT 0
            );
            CREATE INDEX idx_audit_verdict ON audit_packets(verdict, ts);
            INSERT INTO audit_packets (id, ts, topic, clientid, verdict, len, ban)
            VALUES (8, '2026-01-02 03:04:05.000', 'FMO/RAW', 'old-offline-client', 'KICK', 72, 1);
            PRAGMA user_version = 1;
            """;
        cmd.ExecuteNonQuery();
        if (partiallyMigrated)
        {
            cmd.CommandText = "ALTER TABLE audit_packets ADD COLUMN root_fingerprint TEXT";
            cmd.ExecuteNonQuery();
        }

        var db = new Database(path);
        var legacy = Assert.Single(db.QueryAuditPackets(Timestamp, Timestamp, "KICK"));
        Assert.Equal("old-offline-client", legacy.ClientId);
        Assert.True(legacy.Ban);

        cmd.CommandText = "SELECT root_fingerprint, user_fingerprint, event_id FROM audit_packets WHERE id = 8";
        using (var reader = cmd.ExecuteReader())
        {
            Assert.True(reader.Read());
            Assert.True(reader.IsDBNull(0));
            Assert.True(reader.IsDBNull(1));
            Assert.True(reader.IsDBNull(2));
        }
        cmd.CommandText = "PRAGMA user_version";
        Assert.Equal(2L, cmd.ExecuteScalar());
        cmd.CommandText = "SELECT name FROM sqlite_master WHERE type = 'index' AND name = 'idx_audit_verdict'";
        Assert.Equal("idx_audit_verdict", cmd.ExecuteScalar());

        var reopened = new Database(path);
        Assert.Equal("old-offline-client", Assert.Single(reopened.QueryAuditPackets(Timestamp, Timestamp, null)).ClientId);
    }

    [Fact]
    public void Full_reset_removes_audit_fingerprints_along_with_admin_data()
    {
        var db = new Database(Path.Combine(_directory.FullName, "reset.db"));
        db.WriteAuditPacket(new AuditPacketRow
        {
            Ts = Timestamp,
            Topic = "FMO/RAW",
            ClientId = "fixture-client",
            Verdict = "KICK",
            RootFingerprint = Root,
            UserFingerprint = User,
            EventId = Guid.NewGuid().ToString("D"),
        });

        db.ClearAll();

        Assert.Empty(db.QueryAuditPackets(Timestamp, Timestamp, verdict: null));
    }

    [Theory]
    [InlineData(null, true, false, false)]
    [InlineData("0", true, false, false)]
    [InlineData("1,1", true, false, false)]
    [InlineData("1", false, false, false)]
    [InlineData("1", true, false, true)]
    [InlineData("1", true, true, true)]
    [InlineData("1", true, false, true, true)]
    public async Task Ingest_snapshots_only_valid_fingerprints_from_trusted_broker_attributes(
        string? marker, bool validToken, bool invalidUser, bool trusted, bool parsed = false)
    {
        var dbPath = Path.Combine(_directory.FullName, "ingest.db");
        var db = new Database(dbPath);
        var settings = new AppSettings(db);
        var ingest = new TopicIngestService(db) { IdentityControlEnabled = false };
        var emqx = new EmqxClient();
        var collector = new CollectorService(emqx, db, new HostHealthCollector(), NullLogger<CollectorService>.Instance);
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Services.AddSingleton(db);
        builder.Services.AddSingleton(ingest);
        var notifySettings = new AuditNotificationSettings(db, dbPath, _ => null);
        using var mail = new AuditMailService(notifySettings, NullLogger<AuditMailService>.Instance);
        using var webhook = new AuditWebhookService(notifySettings, db, NullLogger<AuditWebhookService>.Instance);
        builder.Services.AddSingleton(new AuditNotifications(mail, webhook));
        await using var app = builder.Build();
        app.MapTopicEndpoints(settings, 0, ingest, emqx, db, collector);
        app.MapBlacklistEndpoints(emqx, db, collector, ingest, settings);
        await app.StartAsync();
        using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/ingest")
        {
            Content = JsonContent.Create(new
            {
                topic = "FMO/RAW", clientid = "offline-after-event", payload = parsed ? MismatchedPacket() : "AQ==",
                client_attrs = new
                {
                    callsign = "BG5AAA", uid = 42,
                    fmo_root_fingerprint = Root,
                    fmo_user_fingerprint = invalidUser ? "invalid" : User,
                    fmo_ca_contact_email = "test@example.invalid"
                },
            }),
        };
        request.Headers.Add("X-Ingest-Token", validToken ? settings.IngestToken : "invalid");
        if (marker != null) request.Headers.TryAddWithoutValidation("X-FAS-Audit-Attrs", marker.Split(','));
        using var response = await client.SendAsync(request);
        var date = DateTime.Now;
        var from = date.AddDays(-1).ToString("yyyy-MM-ddTHH:mm", CultureInfo.InvariantCulture);
        var to = date.AddDays(1).ToString("yyyy-MM-ddTHH:mm", CultureInfo.InvariantCulture);
        var history = await client.GetFromJsonAsync<JsonElement>($"/api/audit-packets?from={from}&to={to}");
        var rows = history.GetProperty("rows").EnumerateArray();
        if (!validToken)
        {
            Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
            Assert.Empty(rows);
            return;
        }

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var saved = Assert.Single(rows);
        Assert.Equal("offline-after-event", saved.GetProperty("clientId").GetString());
        Assert.Equal(parsed ? "KICK" : "FAIL", saved.GetProperty("verdict").GetString());
        Assert.Equal(trusted ? Root : null, saved.GetProperty("rootFingerprint").GetString());
        Assert.Equal(trusted && !invalidUser ? User : null, saved.GetProperty("userFingerprint").GetString());
        Assert.True(Guid.TryParseExact(saved.GetProperty("eventId").GetString(), "D", out _));
        Assert.False(saved.TryGetProperty("caContactEmail", out _));
    }

    private static string MismatchedPacket()
    {
        var raw = new byte[72];
        "BG5ZZZ"u8.CopyTo(raw.AsSpan(10));
        BinaryPrimitives.WriteUInt32LittleEndian(raw.AsSpan(6), 43);
        BinaryPrimitives.WriteUInt32LittleEndian(raw.AsSpan(30), (uint)raw.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(raw.AsSpan(36), 0x6522DF69); // CRC32 of eight zero bytes
        return Convert.ToBase64String(raw);
    }

    public void Dispose()
    {
        foreach (var db in _directory.GetFiles("*.db"))
        {
            using var conn = new SqliteConnection($"Data Source={db.FullName}");
            SqliteConnection.ClearPool(conn);
        }
        _directory.Delete(recursive: true);
    }
}
