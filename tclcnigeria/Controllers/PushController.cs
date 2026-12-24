using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using Npgsql;
using WebPush;

namespace tclcnigeria.Controllers
{
    public class PushSubDto
    {
        public string? Endpoint { get; set; }
        public PushKeysDto? Keys { get; set; }
    }

    public class PushKeysDto
    {
        public string? P256dh { get; set; }
        public string? Auth { get; set; }
    }

    [ApiController]
    [Route("api/push")]
    [IgnoreAntiforgeryToken]
    public class PushController : ControllerBase
    {
        private readonly IConfiguration _cfg;
        private readonly ILogger<PushController> _log;
        private static readonly SemaphoreSlim Gate = new(1, 1);
        private static bool _ready;
        private static readonly WebPushClient Client = new();

        public PushController(IConfiguration cfg, ILogger<PushController> log)
        {
            _cfg = cfg;
            _log = log;
        }

        private async Task<NpgsqlConnection> OpenAsync()
        {
            var cs = _cfg.GetConnectionString("DefaultConnection") ?? throw new InvalidOperationException("No connection string");
            var conn = new NpgsqlConnection(cs);
            await conn.OpenAsync();
            if (!_ready)
            {
                await Gate.WaitAsync();
                try
                {
                    if (!_ready)
                    {
                        const string ddl = """
                            CREATE TABLE IF NOT EXISTS "PushSubscriptions" (
                                "Id" serial PRIMARY KEY,
                                "Endpoint" text NOT NULL UNIQUE,
                                "P256dh" text NOT NULL,
                                "Auth" text NOT NULL,
                                "CreatedAt" timestamptz NOT NULL DEFAULT now()
                            );
                            CREATE TABLE IF NOT EXISTS "PushLog" (
                                "Key" text NOT NULL,
                                "Day" date NOT NULL,
                                "SentAt" timestamptz NOT NULL DEFAULT now(),
                                "Recipients" int NOT NULL DEFAULT 0,
                                PRIMARY KEY ("Key", "Day")
                            );
                            CREATE TABLE IF NOT EXISTS "PushConfig" (
                                "Id" int PRIMARY KEY,
                                "PublicKey" text NOT NULL,
                                "PrivateKey" text NOT NULL
                            );
                            """;
                        await using var cmd = new NpgsqlCommand(ddl, conn);
                        await cmd.ExecuteNonQueryAsync();
                        _ready = true;
                    }
                }
                finally
                {
                    Gate.Release();
                }
            }
            return conn;
        }

        private static async Task<(string pub, string priv)?> ReadVapidAsync(NpgsqlConnection conn)
        {
            const string sql = """
                SELECT "PublicKey", "PrivateKey" FROM "PushConfig" WHERE "Id" = 1
                """;
            await using var cmd = new NpgsqlCommand(sql, conn);
            await using var r = await cmd.ExecuteReaderAsync();
            if (await r.ReadAsync()) return (r.GetString(0), r.GetString(1));
            return null;
        }

        private static async Task<(string pub, string priv)> GetVapidAsync(NpgsqlConnection conn)
        {
            var existing = await ReadVapidAsync(conn);
            if (existing != null) return existing.Value;
            var v = VapidHelper.GenerateVapidKeys();
            const string ins = """
                INSERT INTO "PushConfig" ("Id", "PublicKey", "PrivateKey") VALUES (1, @a, @b)
                ON CONFLICT ("Id") DO NOTHING
                """;
            await using (var cmd = new NpgsqlCommand(ins, conn))
            {
                cmd.Parameters.AddWithValue("a", v.PublicKey);
                cmd.Parameters.AddWithValue("b", v.PrivateKey);
                await cmd.ExecuteNonQueryAsync();
            }
            var again = await ReadVapidAsync(conn);
            return again ?? (v.PublicKey, v.PrivateKey);
        }

        [HttpGet("key")]
        public async Task<IActionResult> Key()
        {
            await using var conn = await OpenAsync();
            var vapid = await GetVapidAsync(conn);
            Response.Headers["Cache-Control"] = "no-store";
            return Ok(new { publicKey = vapid.pub });
        }

        [HttpPost("subscribe")]
        public async Task<IActionResult> Subscribe([FromBody] PushSubDto dto)
        {
            var ep = dto.Endpoint;
            var p = dto.Keys?.P256dh;
            var a = dto.Keys?.Auth;
            if (string.IsNullOrWhiteSpace(ep) || string.IsNullOrWhiteSpace(p) || string.IsNullOrWhiteSpace(a)) return BadRequest();
            if (!ep.StartsWith("https://") || ep.Length > 2000 || p.Length > 300 || a.Length > 100) return BadRequest();
            await using var conn = await OpenAsync();
            const string sql = """
                INSERT INTO "PushSubscriptions" ("Endpoint", "P256dh", "Auth") VALUES (@e, @p, @a)
                ON CONFLICT ("Endpoint") DO UPDATE SET "P256dh" = EXCLUDED."P256dh", "Auth" = EXCLUDED."Auth"
                """;
            await using var cmd = new NpgsqlCommand(sql, conn);
            cmd.Parameters.AddWithValue("e", ep);
            cmd.Parameters.AddWithValue("p", p);
            cmd.Parameters.AddWithValue("a", a);
            await cmd.ExecuteNonQueryAsync();
            return Ok(new { ok = true });
        }

        private static async Task<List<(string ep, string p, string a)>> LoadSubsAsync(NpgsqlConnection conn)
        {
            var list = new List<(string, string, string)>();
            const string sql = """
                SELECT "Endpoint", "P256dh", "Auth" FROM "PushSubscriptions"
                """;
            await using var cmd = new NpgsqlCommand(sql, conn);
            await using var r = await cmd.ExecuteReaderAsync();
            while (await r.ReadAsync()) list.Add((r.GetString(0), r.GetString(1), r.GetString(2)));
            return list;
        }

        private async Task<(int ok, int failed, List<string> dead)> SendAllAsync(
            List<(string ep, string p, string a)> subs, (string pub, string priv) vapid,
            string title, string body, string url, string tag)
        {
            var payload = JsonSerializer.Serialize(new { title, body, url, tag });
            var details = new VapidDetails("mailto:adejazzmind@gmail.com", vapid.pub, vapid.priv);
            int ok = 0, failed = 0;
            var dead = new ConcurrentBag<string>();
            await Parallel.ForEachAsync(subs, new ParallelOptions { MaxDegreeOfParallelism = 8 }, async (s, _) =>
            {
                try
                {
                    await Client.SendNotificationAsync(new PushSubscription(s.ep, s.p, s.a), payload, details);
                    Interlocked.Increment(ref ok);
                }
                catch (WebPushException ex) when (ex.StatusCode == HttpStatusCode.Gone || ex.StatusCode == HttpStatusCode.NotFound)
                {
                    dead.Add(s.ep);
                }
                catch (Exception ex)
                {
                    Interlocked.Increment(ref failed);
                    _log.LogWarning(ex, "Push send failed");
                }
            });
            return (ok, failed, dead.ToList());
        }

        private static async Task RemoveDeadAsync(NpgsqlConnection conn, List<string> dead)
        {
            if (dead.Count == 0) return;
            const string sql = """
                DELETE FROM "PushSubscriptions" WHERE "Endpoint" = ANY(@e)
                """;
            await using var cmd = new NpgsqlCommand(sql, conn);
            cmd.Parameters.AddWithValue("e", dead.ToArray());
            await cmd.ExecuteNonQueryAsync();
        }

        private bool Authorized()
        {
            var expected = (_cfg["PUSH_CRON_KEY"] ?? "").Trim();
            var supplied = Request.Headers["X-Push-Key"].ToString();
            if (string.IsNullOrEmpty(expected) || string.IsNullOrEmpty(supplied)) return false;
            return CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(supplied), Encoding.UTF8.GetBytes(expected));
        }

        // Safe check: shows whether the key is set, its length, and a short fingerprint (not the key).
        [HttpGet("status")]
        public IActionResult Status()
        {
            var expected = (_cfg["PUSH_CRON_KEY"] ?? "").Trim();
            var fp = expected.Length == 0 ? "" : Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(expected)))[..8];
            return Ok(new { configured = expected.Length > 0, length = expected.Length, fingerprint = fp });
        }
        // Called by the GitHub timer. Sends whatever is due right now (Lagos time).
        [HttpPost("send")]
        public async Task<IActionResult> Send([FromQuery] bool test = false)
        {
            if (!Authorized()) return Unauthorized();
            var now = DateTime.UtcNow.AddHours(1); // Lagos is UTC+1, no daylight saving
            await using var conn = await OpenAsync();
            var vapid = await GetVapidAsync(conn);
            var subs = await LoadSubsAsync(conn);

            if (test)
            {
                var t = await SendAllAsync(subs, vapid, "TCLC Nigeria", "Test notification. Your phone alerts are working!", "/", "test");
                await RemoveDeadAsync(conn, t.dead);
                return Ok(new { test = true, subscribers = subs.Count, sent = t.ok, failed = t.failed, removed = t.dead.Count });
            }

            var day = DateOnly.FromDateTime(now);
            int sentToday;
            const string countSql = """
                SELECT count(*) FROM "PushLog" WHERE "Day" = @d
                """;
            await using (var cc = new NpgsqlCommand(countSql, conn))
            {
                cc.Parameters.AddWithValue("d", day);
                sentToday = Convert.ToInt32(await cc.ExecuteScalarAsync());
            }

            var due = SlotsFor(now).Where(s => now >= s.At && now < s.At.AddMinutes(90)).OrderBy(s => s.At).ToList();
            var sentKeys = new List<string>();
            foreach (var slot in due)
            {
                if (sentToday >= 2) break;
                const string logSql = """
                    INSERT INTO "PushLog" ("Key", "Day") VALUES (@k, @d) ON CONFLICT DO NOTHING
                    """;
                int rows;
                await using (var lc = new NpgsqlCommand(logSql, conn))
                {
                    lc.Parameters.AddWithValue("k", slot.Key);
                    lc.Parameters.AddWithValue("d", day);
                    rows = await lc.ExecuteNonQueryAsync();
                }
                if (rows == 0) continue; // already sent today
                var res = await SendAllAsync(subs, vapid, slot.Title, slot.Body, "/Events", slot.Key);
                await RemoveDeadAsync(conn, res.dead);
                const string updSql = """
                    UPDATE "PushLog" SET "Recipients" = @r WHERE "Key" = @k AND "Day" = @d
                    """;
                await using (var uc = new NpgsqlCommand(updSql, conn))
                {
                    uc.Parameters.AddWithValue("r", res.ok);
                    uc.Parameters.AddWithValue("k", slot.Key);
                    uc.Parameters.AddWithValue("d", day);
                    await uc.ExecuteNonQueryAsync();
                }
                sentToday++;
                sentKeys.Add(slot.Key + " (" + res.ok + " ok, " + res.failed + " failed)");
            }
            return Ok(new { nowLagos = now.ToString("yyyy-MM-dd HH:mm"), subscribers = subs.Count, dueNow = due.Select(x => x.Key), sent = sentKeys });
        }

        // ---------- schedule (Lagos time) ----------
        private record Slot(string Key, DateTime At, string Title, string Body);

        private const string Dot = " \u00B7 ";

        private static string? SeriesFor(DateTime sunday)
        {
            var s = sunday.Date;
            if (s == new DateTime(2026, 12, 6)) return "The Power of Thanksgiving, Part 1: Multiplication (John 6:11)";
            if (s == new DateTime(2026, 12, 13)) return "The Power of Thanksgiving, Part 2: Wholeness (Luke 17:17-19)";
            if (s == new DateTime(2026, 12, 27)) return "The Power of Thanksgiving, Part 3: Total Victory (2 Chronicles 20:20-25)";
            return null;
        }

        private static string SundayBody(DateTime sunday)
        {
            var series = SeriesFor(sunday);
            return "First Service 7:30 AM" + Dot + "Second Service 10:00 AM" + (series == null ? "" : ". " + series);
        }

        private static bool FirstFriday(DateTime x) => x.DayOfWeek == DayOfWeek.Friday && x.Day <= 7;

        private static List<Slot> SlotsFor(DateTime now)
        {
            var d = now.Date;
            var list = new List<Slot>();
            DateTime T(int h, int m = 0) => d.AddHours(h).AddMinutes(m);
            var carolDay = new DateTime(2026, 12, 20);
            var dow = d.DayOfWeek;

            if (dow == DayOfWeek.Monday && d != new DateTime(2026, 12, 28))
                list.Add(new Slot("mon-2d", T(9), "In 2 days: Faith Clinic & Bible Study", "Wednesday" + Dot + "Faith Clinic 10:00 AM" + Dot + "Bible Study 6:00 PM. Plan ahead and invite someone!"));
            if (dow == DayOfWeek.Tuesday && d != new DateTime(2026, 12, 29))
                list.Add(new Slot("tue-eve", T(12), "Tomorrow: Faith Clinic & Bible Study", "Faith Clinic 10:00 AM" + Dot + "Bible Study 6:00 PM. We look forward to seeing you!"));
            if (dow == DayOfWeek.Wednesday && d != new DateTime(2026, 12, 30))
                list.Add(new Slot("wed-day", T(8, 30), "Today: Faith Clinic & Bible Study", "Faith Clinic 10:00 AM" + Dot + "Bible Study 6:00 PM. God has something for you."));
            if (dow == DayOfWeek.Friday && d.AddDays(2) != carolDay)
                list.Add(new Slot("fri-2d", T(9), "In 2 days: Sunday Services", SundayBody(d.AddDays(2))));
            if (dow == DayOfWeek.Saturday && d.AddDays(1) != carolDay)
                list.Add(new Slot("sat-eve", T(12), "Tomorrow: Sunday Services", SundayBody(d.AddDays(1))));
            if (dow == DayOfWeek.Sunday && d != carolDay)
                list.Add(new Slot("sun-day", T(6, 30), "Today: Sunday Services", SundayBody(d)));

            if (dow == DayOfWeek.Thursday && FirstFriday(d.AddDays(1)))
                list.Add(new Slot("lords-eve", T(12), "Tomorrow night: The Lords' Night", "First Friday" + Dot + "11:00 PM. Prepare your heart for a night in His presence."));
            if (FirstFriday(d))
                list.Add(new Slot("lords-day", T(20), "Tonight: The Lords' Night", "11:00 PM. Do not miss it. Come and be blessed!"));

            if (d >= new DateTime(2026, 12, 14) && d <= carolDay)
            {
                var left = (carolDay - d).Days;
                var title = left == 0 ? "Today: A Christmas Carol" : left == 1 ? "Tomorrow: A Christmas Carol" : "A Christmas Carol: " + left + " days to go";
                list.Add(new Slot("carol", T(9), title, "The Sacrifice of Praise (Hebrews 13:15)" + Dot + "Sunday, 20 December. Come and sing with us!"));
            }

            if (d == new DateTime(2026, 12, 24))
                list.Add(new Slot("xmas-eve", T(12), "Tomorrow: Christmas Day", "Immanuel (Matthew 1:23). Christmas service 10:00 AM to 12 noon in all TCLC parishes. Come and celebrate with us!"));
            if (d == new DateTime(2026, 12, 25))
                list.Add(new Slot("xmas-day", T(8), "Today: Christmas Day", "Immanuel (Matthew 1:23). Christmas service today, 10:00 AM to 12 noon, in all TCLC parishes. Merry Christmas!"));

            const string fastBody = "Taking Possession (Joshua 1:3-5). Join us in prayer!";
            if (d == new DateTime(2026, 12, 27))
                list.Add(new Slot("fast-2d", T(12), "In 2 days: 72-Hour Prayer & Fasting", "Camping Retreat, Tuesday 29 to Thursday 31 December, at 25 Kudirat Soule St, Ifako-Ijaiye. " + fastBody));
            if (d == new DateTime(2026, 12, 28))
                list.Add(new Slot("fast-eve", T(12), "Tonight: Prayer & Fasting opens", "Registration and opening service 11:00 PM to midnight at 25 Kudirat Soule St, off Coker St, Ifako-Ijaiye. " + fastBody));
            if (d == new DateTime(2026, 12, 29))
                list.Add(new Slot("fast-d1", T(6), "Day 1 of 3: Prayer & Fasting", "Miracle Service 7:00 AM" + Dot + "Teaching 10:00 AM" + Dot + "Discussion 2:00 PM" + Dot + "Evening 6:00 PM. " + fastBody));
            if (d == new DateTime(2026, 12, 30))
                list.Add(new Slot("fast-d2", T(6), "Day 2 of 3: Prayer & Fasting", "Miracle Service 7:00 AM" + Dot + "Teaching 10:00 AM" + Dot + "Discussion 2:00 PM" + Dot + "Evening 6:00 PM. " + fastBody));
            if (d == new DateTime(2026, 12, 31))
                list.Add(new Slot("fast-d3", T(6), "Final day: Prayer & Fasting", "Miracle Service 7:00 AM" + Dot + "Teaching 10:00 AM" + Dot + "Discussion 2:00 PM" + Dot + "Blessing of materials 5:00 PM. CROSSOVER SERVICE tonight, 9:00 PM to midnight!"));

            return list;
        }
    }
}