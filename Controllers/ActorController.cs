using ckapi.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.Sqlite;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.Processing;
using System.Text.Json.Serialization;

namespace ckapi.Controllers;

/// <summary>
/// 演员相关接口
/// </summary>
[ApiController]
[Route("api/[controller]")]
public class ActorController : ControllerBase
{
    private readonly ILogger<ActorController> _logger;
    private readonly IConfiguration _config;
    private readonly Utils.SQLiteHelper _db;
    private readonly Services.ScrapeJob _job;
    /// <summary>档案源按 key 取：avwiki / laoshi。加第三个源不用再动这个控制器</summary>
    private readonly Dictionary<string, IActorSource> _sources;

    public ActorController(
        ILogger<ActorController> logger, IConfiguration config, Utils.SQLiteHelper db,
        IEnumerable<IActorSource> sources, Services.ScrapeJob job)
    {
        _logger = logger;
        _config = config;
        _db = db;
        _sources = sources.ToDictionary(s => s.Key, StringComparer.OrdinalIgnoreCase);
        _job = job;
    }

    private SqliteConnection GetConnection()
    {
        return new SqliteConnection(_config.GetConnectionString("DefaultConnection"));
    }

    /// <summary>
    /// 获取演员列表
    /// </summary>
    [HttpGet]
    public IActionResult GetActors([FromQuery] int page = 1, [FromQuery] int pageSize = 20, [FromQuery] string? keyword = null, [FromQuery] string? country = null,
        [FromQuery] string? sortBy = null, [FromQuery] bool? hasPortrait = null, [FromQuery] string? birthYear = null)
    {
        try
        {
            page = Utils.Paging.ClampPage(page);
            pageSize = Utils.Paging.ClampSize(pageSize);
            var offset = (page - 1) * pageSize;
            var whereClause = "WHERE 1=1";
            var parameters = new List<SqliteParameter>();

            // 排序
            var orderBy = sortBy?.ToLower() switch
            {
                "name" => "a.name ASC",
                "likecount" => "like_count DESC",
                "videocount" => "video_count DESC",
                _ => "like_count DESC"
            };
            // 并列行按 id 收尾，保证翻页结果稳定
            orderBy += ", a.id ASC";

            var kw = (keyword ?? "").Trim();
            // 关键字的匹配放在"其他条件都拼完"之后再决定（见下面 conn.Open() 后面那段）：
            // 要先知道当前这一屏里有没有精确命中，才能决定用判等还是回退模糊。

            if (!string.IsNullOrEmpty(country))
            {
                whereClause += " AND a.country = @country";
                parameters.Add(new SqliteParameter("@country", country));
            }

            // 「有没有脸」按有没有图片记录判：实测有图的人 1083、有主图的人也是 1083，
            // 两种口径现在等价，用 EXISTS 少一层子查询语义
            if (hasPortrait == true) whereClause += " AND EXISTS (SELECT 1 FROM actor_images ai WHERE ai.actor_id = a.id)";
            else if (hasPortrait == false) whereClause += " AND NOT EXISTS (SELECT 1 FROM actor_images ai WHERE ai.actor_id = a.id)";

            // 生日按"哪一年出生"筛：库里存的可能是 1990、1990-05 或 1990-05-16，
            // 所以统一取前四位比。'none' 是没有生日的人（空值有 NULL 和空串两种长相）
            if (birthYear == "none") whereClause += " AND (a.birthdate IS NULL OR TRIM(a.birthdate) = '')";
            else if (IsBirthYear(birthYear))
            {
                whereClause += " AND SUBSTR(a.birthdate, 1, 4) = @by";
                parameters.Add(new SqliteParameter("@by", birthYear));
            }

            using var conn = GetConnection();
            conn.Open();

            if (kw.Length > 0)
            {
                // 关键字：**精确优先，一条精确都没有才回退模糊**（2026-10-05 定的口径）。
                // 判等是主口径——别名已经一行一个存在 actor_aliases，打全名或整条曾用名就该只出那一个人。
                // 但纯判等有个真实的坑：罗马音别名 "Airi Suzumura" 少打那个空格就什么都搜不到，
                // 而一个人可能有 20 条曾用名，记不全很正常。
                // 所以先探一次"当前这一屏里有没有精确命中"：有就只给精确的，一条都没有才换 LIKE，
                // 这样精确结果不会被模糊噪声顶下去，也不会让人搜不出东西。
                // 探测必须在其他条件（地区/头像/出生年）都拼完之后做，
                // 否则会出现"别的筛选下搜得到、加了地区就空着"这种说不通的结果。
                const string exact = @" AND (a.name = @keyword COLLATE NOCASE
                            OR EXISTS (SELECT 1 FROM actor_aliases aa
                                       WHERE aa.actor_id = a.id AND aa.alias = @keyword COLLATE NOCASE))";
                // 模糊那支单独一个参数：判等要的是原样，LIKE 要的是转义过的（关键字里的 % 和 _
                // 不该当通配符使），共用一个值的话必然有一边是错的。
                // 多绑一个参数没有成本——这一支没被选中时它只是没被引用而已。
                var esc = Utils.Like.EscapeClause;
                var fuzzy = $@" AND (a.name LIKE '%' || @kw_like || '%'{esc}
                            OR EXISTS (SELECT 1 FROM actor_aliases aa
                                       WHERE aa.actor_id = a.id AND aa.alias LIKE '%' || @kw_like || '%'{esc}))";
                parameters.Add(new SqliteParameter("@keyword", kw));
                parameters.Add(new SqliteParameter("@kw_like", Utils.Like.Escape(kw)));

                bool hasExact;
                using (var probe = new SqliteCommand($"SELECT COUNT(*) FROM actors a {whereClause}{exact}", conn))
                {
                    foreach (var p in parameters) probe.Parameters.Add(new SqliteParameter(p.ParameterName, p.Value));
                    hasExact = Convert.ToInt32(probe.ExecuteScalar()) > 0;
                }

                whereClause += hasExact ? exact : fuzzy;
            }

            // 总数
            var countSql = $"SELECT COUNT(*) FROM actors a {whereClause}";
            using (var countCmd = new SqliteCommand(countSql, conn))
            {
                foreach (var p in parameters) countCmd.Parameters.Add(new SqliteParameter(p.ParameterName, p.Value));
                var total = Convert.ToInt32(countCmd.ExecuteScalar());

                // 列表 + video_count 子查询
                var sql = $@"
                    SELECT a.*, 
                        (SELECT COUNT(*) FROM video_actors va WHERE va.actor_id = a.id) as video_count,
                        (SELECT COUNT(*) FROM video_actors va2 
                         JOIN videos v ON va2.video_id = v.id 
                         JOIN video_likes vl ON v.id = vl.video_id AND vl.target_type = 'video'
                         WHERE va2.actor_id = a.id) as like_count,
                        (SELECT COUNT(*) FROM video_actors va3 
                         JOIN videos v2 ON va3.video_id = v2.id 
                         {VideoCardQuery.FileJoinFor("v2")}
                         WHERE va3.actor_id = a.id AND IFNULL(df.file_size, 0) = 0) as unloaded_count,
                        (SELECT GROUP_CONCAT(alias, char(31)) FROM actor_aliases aa2 WHERE aa2.actor_id = a.id) as aliases,
                        -- 列表也要带 links：编辑框是从列表行打开的，缺了它一保存就把外链抹掉
                        (SELECT GROUP_CONCAT(kind || char(31) || url, char(30)) FROM actor_links al WHERE al.actor_id = a.id) as links,
                        -- 只有主图参与列表展示：脸只出现在演员列表这一页，别处仍不放头像
                        (SELECT ai2.file_name FROM actor_images ai2
                          WHERE ai2.actor_id = a.id AND ai2.is_primary = 1 LIMIT 1) as avatar
                    FROM actors a
                    {whereClause}
                    ORDER BY " + orderBy + @"
                    LIMIT @pageSize OFFSET @offset";

                using var cmd = new SqliteCommand(sql, conn);
                foreach (var p in parameters) cmd.Parameters.Add(new SqliteParameter(p.ParameterName, p.Value));
                cmd.Parameters.Add(new SqliteParameter("@pageSize", pageSize));
                cmd.Parameters.Add(new SqliteParameter("@offset", offset));

                using var reader = cmd.ExecuteReader();
                var actors = new List<object>();
                while (reader.Read())
                {
                    actors.Add(new
                    {
                        id = reader["id"].ToString(),
                        name = reader["name"].ToString(),
                        aliases = SplitAliases(reader["aliases"]),
                        links = SplitLinks(reader["links"]),
                        avatar = reader["avatar"] is null or DBNull ? null : reader["avatar"].ToString(),
                        birthdate = reader["birthdate"] is null or DBNull ? null : reader["birthdate"].ToString(),
                        country = reader["country"] == DBNull.Value ? null : reader["country"].ToString(),
                        bio = reader["bio"] == DBNull.Value ? null : reader["bio"].ToString(),
                        videoCount = reader["video_count"] == DBNull.Value ? 0 : Convert.ToInt32(reader["video_count"]),
                        likeCount = reader["like_count"] == DBNull.Value ? 0 : Convert.ToInt32(reader["like_count"]),
                        unloadedCount = reader["unloaded_count"] == DBNull.Value ? 0 : Convert.ToInt32(reader["unloaded_count"])
                    });
                }

                return Ok(new { success = true, data = actors, total, page, pageSize });
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "获取演员列表失败");
            return StatusCode(500, new { success = false, message = Utils.Api.InternalErrorMessage });
        }
    }

    /// <summary>
    /// 获取演员详情
    /// </summary>
    [HttpGet("{id}")]
    public IActionResult GetActor(string id)
    {
        try
        {
            using var conn = GetConnection();
            conn.Open();

            var sql = $@"SELECT a.*, 
                        (SELECT COUNT(*) FROM video_likes vl 
                         JOIN video_actors va ON vl.video_id = va.video_id 
                         WHERE va.actor_id = a.id) as like_count,
                        (SELECT GROUP_CONCAT(alias, char(31)) FROM actor_aliases aa WHERE aa.actor_id = a.id) as aliases,
                        -- 值不值得去档案源问一句：不值得时前端直接把抓取按钮藏掉
                        IFNULL({ActorGate.EligibleSql}, 0) as scrapeable
                        FROM actors a WHERE a.id = @id";
            using var cmd = new SqliteCommand(sql, conn);
            cmd.Parameters.Add(new SqliteParameter("@id", id));

            string? name, country, bio, birthdate;
            bool scrapeable;
            List<string> aliases;
            int likeCount;
            using (var reader = cmd.ExecuteReader())
            {
                if (!reader.Read())
                    return NotFound(new { success = false, message = "演员不存在" });

                name = reader["name"].ToString();
                country = reader["country"] is null or DBNull ? null : reader["country"].ToString();
                bio = reader["bio"] is null or DBNull ? null : reader["bio"].ToString();
                birthdate = reader["birthdate"] is null or DBNull ? null : reader["birthdate"].ToString();
                scrapeable = Convert.ToInt32(reader["scrapeable"]) == 1;
                aliases = SplitAliases(reader["aliases"]);
                likeCount = reader["like_count"] is null or DBNull ? 0 : Convert.ToInt32(reader["like_count"]);
            }

            // 外链与图片各要一次查询，所以前面的 reader 必须先关掉：
            // Microsoft.Data.Sqlite 不支持多个活动结果集，叠着发会把连接状态搞乱
            return Ok(new
            {
                success = true,
                data = new
                {
                    id,
                    name,
                    aliases,
                    country,
                    bio,
                    birthdate,
                    scrapeable,
                    likeCount,
                    links = ReadLinks(conn, id),
                    images = ReadImages(conn, id)
                }
            });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "获取演员详情失败");
            return StatusCode(500, new { success = false, message = Utils.Api.InternalErrorMessage });
        }
    }

    /// <summary>
    /// 添加演员
    /// </summary>
    [HttpPost]
    public IActionResult AddActor([FromBody] AddActorRequest request)
    {
        try
        {
            // 姓名按 Trim 后的值存：带着首尾空格存进去，按整名检索就永远找不到这个人
            var name = (request.Name ?? "").Trim();
            if (name.Length == 0)
                return Ok(new { success = false, message = "演员姓名不能为空" });

            var id = Guid.NewGuid().ToString("N").ToUpper();
            var now = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");

            using var conn = GetConnection();
            conn.Open();

            // 检查重名
            using (var checkCmd = new SqliteCommand("SELECT COUNT(*) FROM actors WHERE name = @name", conn))
            {
                checkCmd.Parameters.Add(new SqliteParameter("@name", name));
                if (Convert.ToInt32(checkCmd.ExecuteScalar()) > 0)
                    return Ok(new { success = false, message = "演员已存在" });
            }

            var sql = @"INSERT INTO actors (id, name, country, bio, birthdate, ctime)
                        VALUES (@id, @name, @country, @bio, @birthdate, @addedAt)";
            using var cmd = new SqliteCommand(sql, conn);
            cmd.Parameters.Add(new SqliteParameter("@id", id));
            cmd.Parameters.Add(new SqliteParameter("@name", name));
            cmd.Parameters.Add(new SqliteParameter("@country", (object?)request.Country ?? DBNull.Value));
            cmd.Parameters.Add(new SqliteParameter("@bio", (object?)request.Bio ?? DBNull.Value));
            cmd.Parameters.Add(new SqliteParameter("@birthdate", (object?)NormalizeBirthdate(request.Birthdate) ?? DBNull.Value));
            cmd.Parameters.Add(new SqliteParameter("@addedAt", now));
            cmd.ExecuteNonQuery();

            SaveAliases(conn, id, name, request.Aliases);
            SaveLinks(conn, id, request.Links);

            return Ok(new { success = true, data = new { id, name }, message = "添加成功" });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "添加演员失败");
            return StatusCode(500, new { success = false, message = Utils.Api.InternalErrorMessage });
        }
    }

    /// <summary>
    /// 更新演员
    /// </summary>
    [HttpPut("{id}")]
    public IActionResult UpdateActor(string id, [FromBody] UpdateActorRequest request)
    {
        try
        {
            // 与新增同一口径：姓名按 Trim 后的值存，空名一律拒（原来 `request.Name ?? ""`
            // 会把一个漏传 name 的调用直接清成空名）
            var name = (request.Name ?? "").Trim();
            if (name.Length == 0)
                return Ok(new { success = false, message = "演员姓名不能为空" });

            using var conn = GetConnection();
            conn.Open();

            var sql = @"UPDATE actors SET name = @name, country = @country, bio = @bio, birthdate = @birthdate WHERE id = @id";
            using var cmd = new SqliteCommand(sql, conn);
            cmd.Parameters.Add(new SqliteParameter("@id", id));
            cmd.Parameters.Add(new SqliteParameter("@name", name));
            cmd.Parameters.Add(new SqliteParameter("@country", (object?)request.Country ?? DBNull.Value));
            cmd.Parameters.Add(new SqliteParameter("@bio", (object?)request.Bio ?? DBNull.Value));
            cmd.Parameters.Add(new SqliteParameter("@birthdate", (object?)NormalizeBirthdate(request.Birthdate) ?? DBNull.Value));

            if (cmd.ExecuteNonQuery() <= 0)
                return Ok(new { success = false, message = "演员不存在" });

            SaveAliases(conn, id, name, request.Aliases);
            SaveLinks(conn, id, request.Links);
            return Ok(new { success = true, message = "更新成功" });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "更新演员失败");
            return StatusCode(500, new { success = false, message = Utils.Api.InternalErrorMessage });
        }
    }

    /// <summary>
    /// 删除演员
    /// </summary>
    [Utils.AdminToken]
    [HttpDelete("{id}")]
    public IActionResult DeleteActor(string id)
    {
        try
        {
            using var conn = GetConnection();
            conn.Open();

            // 删除关联
            using (var relCmd = new SqliteCommand("DELETE FROM video_actors WHERE actor_id = @actorId", conn))
            {
                relCmd.Parameters.Add(new SqliteParameter("@actorId", id));
                relCmd.ExecuteNonQuery();
            }

            // 连接串没开 FK 强制，级联不会自己触发，子表一律显式清
            foreach (var child in new[] { "actor_aliases", "actor_links", "actor_images" })
            {
                using var cmd = new SqliteCommand($"DELETE FROM [{child}] WHERE actor_id = @actorId", conn);
                cmd.Parameters.Add(new SqliteParameter("@actorId", id));
                cmd.ExecuteNonQuery();
            }

            // 删除演员
            using (var cmd = new SqliteCommand("DELETE FROM actors WHERE id = @id", conn))
            {
                cmd.Parameters.Add(new SqliteParameter("@id", id));
                if (cmd.ExecuteNonQuery() > 0)
                    return Ok(new { success = true, message = "删除成功" });
                else
                    return Ok(new { success = false, message = "演员不存在" });
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "删除演员失败");
            return StatusCode(500, new { success = false, message = Utils.Api.InternalErrorMessage });
        }
    }

    /// <summary>
    /// 疑似重复演员，两类证据：其中一人的本名恰好挂在对方的曾用名里（强），
    /// 或两人共享某个曾用名（弱，按强→影片数排序）。
    /// 共享曾用名并不等于同一个人（实测里就有把第三个女优的名字同时挂到两人名下的脏数据），
    /// 所以这里只负责把候选摆出来，合不合由人在界面上判断。
    /// </summary>
    [HttpGet("duplicates")]
    public IActionResult GetDuplicates()
    {
        try
        {
            const string sql = @"
                WITH rel AS (
                    -- 强证据：其中一人的本名，恰好挂在另一人的曾用名里
                    SELECT min(a1.id, a2.id) AS id1, max(a1.id, a2.id) AS id2,
                           a1.name AS evidence, 1 AS strong
                    FROM actors a1
                    JOIN actor_aliases t2 ON t2.alias = a1.name
                    JOIN actors a2 ON a2.id = t2.actor_id
                    WHERE a1.id <> a2.id
                    UNION ALL
                    -- 弱证据：共享某个曾用名（也可能是第三个女优的名字被同时挂到两人名下）
                    SELECT min(t1.actor_id, t2.actor_id), max(t1.actor_id, t2.actor_id), t1.alias, 0
                    FROM actor_aliases t1
                    JOIN actor_aliases t2 ON t1.alias = t2.alias AND t1.actor_id < t2.actor_id
                ),
                pairs AS (SELECT id1, id2, evidence, max(strong) AS strong FROM rel GROUP BY id1, id2, evidence),
                -- SQLite 不允许 group_concat(DISTINCT x, sep)：带两个参数就不行，所以上一层先去重
                grouped AS (SELECT id1, id2, group_concat(evidence, char(31)) AS evidences, max(strong) AS strong
                            FROM pairs GROUP BY id1, id2)
                SELECT g.id1, g.id2, g.evidences, g.strong,
                       a1.name AS name1, a2.name AS name2,
                       a1.country AS country1, a2.country AS country2,
                       (SELECT COUNT(*) FROM video_actors v WHERE v.actor_id = g.id1) AS c1,
                       (SELECT COUNT(*) FROM video_actors v WHERE v.actor_id = g.id2) AS c2
                FROM grouped g
                JOIN actors a1 ON a1.id = g.id1
                JOIN actors a2 ON a2.id = g.id2
                ORDER BY g.strong DESC, (c1 + c2) DESC, name1";

            using var conn = GetConnection();
            conn.Open();

            var list = new List<object>();
            using var cmd = new SqliteCommand(sql, conn);
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
                list.Add(new
                {
                    id1 = reader.GetString(0),
                    id2 = reader.GetString(1),
                    name1 = reader["name1"].ToString(),
                    name2 = reader["name2"].ToString(),
                    country1 = reader["country1"] is null or DBNull ? null : reader["country1"].ToString(),
                    country2 = reader["country2"] is null or DBNull ? null : reader["country2"].ToString(),
                    videoCount1 = Convert.ToInt32(reader["c1"]),
                    videoCount2 = Convert.ToInt32(reader["c2"]),
                    strong = Convert.ToInt32(reader["strong"]) == 1,
                    sharedAliases = SplitAliases(reader["evidences"])
                });

            return Ok(new { success = true, data = list, total = list.Count });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "查询疑似重复演员失败");
            return StatusCode(500, new { success = false, message = Utils.Api.InternalErrorMessage });
        }
    }

    /// <summary>
    /// 把 from 并入 to：影片关系改挂、曾用名与外链合并，from 删除。
    ///
    /// 这是全站唯一一个不可撤销的写操作，所以动手前先做一次即时快照。
    /// 被合并方名下还有照片时直接拒绝 —— 图片按 &lt;艳图目录&gt;/&lt;演员ID&gt;/ 定位，
    /// 只把行改挂到目标名下会得到一批 404，磁盘目录得由人先挪。
    /// </summary>
    [Utils.AdminToken]
    [HttpPost("merge")]
    public IActionResult MergeActors([FromBody] MergeActorsRequest request)
    {
        try
        {
            var from = request.From;
            var to = request.To;
            if (string.IsNullOrEmpty(from) || string.IsNullOrEmpty(to))
                return Ok(new { success = false, message = "要合并的两个演员都要指定" });
            if (from == to)
                return Ok(new { success = false, message = "不能把自己和自己合并" });

            using var conn = GetConnection();
            conn.Open();

            string? fromName = null, toName = null;
            using (var q = new SqliteCommand("SELECT id, name FROM actors WHERE id IN (@from, @to)", conn))
            {
                q.Parameters.Add(new SqliteParameter("@from", from));
                q.Parameters.Add(new SqliteParameter("@to", to));
                using var reader = q.ExecuteReader();
                while (reader.Read())
                {
                    if (reader.GetString(0) == from) fromName = reader.GetString(1);
                    else toName = reader.GetString(1);
                }
            }

            if (fromName is null || toName is null)
                return Ok(new { success = false, message = "演员不存在或已被删除" });

            int fromImages;
            using (var q = new SqliteCommand("SELECT COUNT(*) FROM actor_images WHERE actor_id = @id", conn))
            {
                q.Parameters.Add(new SqliteParameter("@id", from));
                fromImages = Convert.ToInt32(q.ExecuteScalar());
            }

            if (fromImages > 0)
                return Ok(new { success = false, message = $"「{fromName}」名下还有 {fromImages} 张照片，请先把照片目录挪到「{toName}」下再合并" });

            _db.BackupDatabase("合并演员前", tag: "pre-merge");

            int movedVideos = 0;
            int mergedAliases = 0;
            int keptLinks = 0;

            using var tx = conn.BeginTransaction();

            // 影片关系：先补到目标名下（同一部片两人都挂着时 OR IGNORE 自然跳过），再清掉来源的
            using (var mv = new SqliteCommand(
                       @"INSERT OR IGNORE INTO video_actors (video_id, actor_id)
                         SELECT video_id, @to FROM video_actors WHERE actor_id = @from;
                         DELETE FROM video_actors WHERE actor_id = @from;", conn, tx))
            {
                mv.Parameters.Add(new SqliteParameter("@from", from));
                mv.Parameters.Add(new SqliteParameter("@to", to));
                mv.ExecuteNonQuery();
                using var cnt = new SqliteCommand("SELECT COUNT(*) FROM video_actors WHERE actor_id = @to", conn, tx);
                cnt.Parameters.Add(new SqliteParameter("@to", to));
                movedVideos = Convert.ToInt32(cnt.ExecuteScalar());
            }

            // 曾用名整组搬过去，并把"她原来叫什么"也留成一条曾用名——艺名换过的人，旧名就是检索入口
            using (var al = new SqliteCommand(
                       @"INSERT OR IGNORE INTO actor_aliases (actor_id, alias)
                         SELECT @to, alias FROM actor_aliases WHERE actor_id = @from;", conn, tx))
            {
                al.Parameters.Add(new SqliteParameter("@from", from));
                al.Parameters.Add(new SqliteParameter("@to", to));
                mergedAliases = al.ExecuteNonQuery();
            }

            using (var own = new SqliteCommand(
                       "INSERT OR IGNORE INTO actor_aliases (actor_id, alias) VALUES (@to, @name)", conn, tx))
            {
                own.Parameters.Add(new SqliteParameter("@to", to));
                own.Parameters.Add(new SqliteParameter("@name", fromName));
                mergedAliases += own.ExecuteNonQuery();
            }

            // 外链走一遍统一规则（按地址去重、每人 ≤10 条），不在 SQL 里另起一套判重口径
            var links = new List<Utils.ActorLink>();
            using (var q = new SqliteCommand("SELECT kind, url FROM actor_links WHERE actor_id IN (@from, @to) ORDER BY actor_id = @to DESC", conn, tx))
            {
                q.Parameters.Add(new SqliteParameter("@from", from));
                q.Parameters.Add(new SqliteParameter("@to", to));
                using var reader = q.ExecuteReader();
                while (reader.Read())
                    links.Add(new Utils.ActorLink { Kind = reader.GetString(0), Url = reader.GetString(1) });
            }

            var merged = Utils.Links.Normalize(links);
            using (var del = new SqliteCommand("DELETE FROM actor_links WHERE actor_id IN (@from, @to)", conn, tx))
            {
                del.Parameters.Add(new SqliteParameter("@from", from));
                del.Parameters.Add(new SqliteParameter("@to", to));
                del.ExecuteNonQuery();
            }

            foreach (var link in merged)
            {
                using var ins = new SqliteCommand(
                    "INSERT INTO actor_links (id, actor_id, kind, url) VALUES (@id, @to, @kind, @url)", conn, tx);
                ins.Parameters.Add(new SqliteParameter("@id", Guid.NewGuid().ToString("N").ToUpper()));
                ins.Parameters.Add(new SqliteParameter("@to", to));
                ins.Parameters.Add(new SqliteParameter("@kind", link.Kind));
                ins.Parameters.Add(new SqliteParameter("@url", link.Url));
                keptLinks += ins.ExecuteNonQuery();
            }

            // 目标缺的字段用来源的补上，已有的不覆盖
            using (var fill = new SqliteCommand(
                       @"UPDATE actors SET
                           country = IFNULL(country, (SELECT country FROM actors WHERE id = @from)),
                           bio     = IFNULL(bio,     (SELECT bio     FROM actors WHERE id = @from))
                         WHERE id = @to", conn, tx))
            {
                fill.Parameters.Add(new SqliteParameter("@from", from));
                fill.Parameters.Add(new SqliteParameter("@to", to));
                fill.ExecuteNonQuery();
            }

            foreach (var child in new[] { "actor_aliases", "actor_links", "actor_images" })
            {
                using var del = new SqliteCommand($"DELETE FROM [{child}] WHERE actor_id = @from", conn, tx);
                del.Parameters.Add(new SqliteParameter("@from", from));
                del.ExecuteNonQuery();
            }

            using (var del = new SqliteCommand("DELETE FROM actors WHERE id = @from", conn, tx))
            {
                del.Parameters.Add(new SqliteParameter("@from", from));
                del.ExecuteNonQuery();
            }

            tx.Commit();

            return Ok(new {
                success = true,
                data = new { to, name = toName, videoCount = movedVideos, aliases = mergedAliases, links = keptLinks },
                message = $"已把「{fromName}」并入「{toName}」：现挂 {movedVideos} 部影片、{keptLinks} 条外链"
            });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "合并演员失败");
            return StatusCode(500, new { success = false, message = Utils.Api.InternalErrorMessage });
        }
    }

    /// <summary>
    /// 地区可选列表（统一取设置里的规范值，与影片/系列一致）
    /// </summary>
    [HttpGet("countries")]
    public IActionResult GetCountries()
    {
        try
        {
            using var conn = GetConnection();
            conn.Open();
            var countries = Utils.Options.CommaList(conn, Utils.Options.Countries);
            return Ok(new { success = true, data = countries });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "获取地区列表失败");
            return StatusCode(500, new { success = false, message = Utils.Api.InternalErrorMessage });
        }
    }

    /// <summary>
    /// 库里出现过的出生年份，升序。生日筛选的下拉框用它 ——
    /// 列真实存在的年份比给一个 1900-2100 的空区间有用。
    /// </summary>
    [HttpGet("birth-years")]
    public IActionResult GetBirthYears()
    {
        try
        {
            using var conn = GetConnection();
            conn.Open();
            var years = new List<string>();
            // 别名不能直接进 WHERE，所以先在子查询里把年份抠出来再筛再排
            using var cmd = new SqliteCommand(@"
                SELECT y FROM (
                    SELECT DISTINCT SUBSTR(birthdate, 1, 4) AS y FROM actors
                     WHERE birthdate IS NOT NULL AND TRIM(birthdate) <> ''
                )
                WHERE LENGTH(y) = 4 AND y BETWEEN '1900' AND '2100'
                ORDER BY y", conn);
            using var reader = cmd.ExecuteReader();
            while (reader.Read()) years.Add(reader.GetString(0));
            return Ok(new { success = true, data = years });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "获取出生年份清单失败");
            return StatusCode(500, new { success = false, message = Utils.Api.InternalErrorMessage });
        }
    }

    /// <summary>生日可能是 1990 / 1990-05 / 1990-05-16 三种长度，前四位都得是真年份才当筛选值用</summary>
    private static bool IsBirthYear(string? raw) =>
        raw is { Length: 4 } && int.TryParse(raw, out var y) && y is >= 1900 and <= 2100;

    /// <summary>
    /// 界面上可选的抓取来源：通道停用的不出现。
    /// </summary>
    [HttpGet("scrape/sources")]
    public IActionResult ScrapeSources() => Ok(new
    {
        success = true,
        data = _job.OpenSources().Select(x => new { key = x.Key, label = x.Label })
    });

    /// <summary>
    /// 获取演员的影片列表。
    /// sort=date（默认）按发行日期升序：演员页是顺着时间线看一个人作品的地方，番号序看不出先后。
    /// 库里 release_date 只有 'YYYY' / 'YYYY-MM' / 'YYYY-MM-DD' 三种写法（写入时校验过），字典序即时间序；
    /// 没日期的排在最后——没日期不等于 1970 年，让它跟有日期的一样抢前排会把时间线打乱。
    /// sort=code 保留原来那套按番号升序。两个分支都是写死的串，不拼参数。
    /// </summary>
    [HttpGet("{id}/videos")]
    public IActionResult GetActorVideos(string id, [FromQuery] int page = 1, [FromQuery] int pageSize = 20,
        [FromQuery] string? subtitle = null, [FromQuery] string? watermark = null,
        [FromQuery] string? resolution = null, [FromQuery] bool? hasFile = null,
        [FromQuery] string? sort = null)
    {
        try
        {
            page = Utils.Paging.ClampPage(page);
            pageSize = Utils.Paging.ClampSize(pageSize);
            var offset = (page - 1) * pageSize;
            using var conn = GetConnection();
            conn.Open();

            var order = string.Equals(sort, "code", StringComparison.OrdinalIgnoreCase)
                ? "v.code ASC, v.id ASC"
                : "CASE WHEN IFNULL(v.release_date, '') = '' THEN 1 ELSE 0 END, v.release_date ASC, v.code ASC, v.id ASC";

            // 片源两维/分辨率/下载状态筛选下沉到 SQL：原先前端在已分页的结果里再过滤一次，
            // 只能筛到当前页，页数不同结果就不同。
            var where = "WHERE va.actor_id = @actorId";
            var parameters = new List<SqliteParameter> { new("@actorId", id) };
            VideoCardQuery.AppendCommonFilters(ref where, parameters, new VideoCardQuery.SourceFilter
            {
                Subtitle = subtitle, Watermark = watermark, Resolution = resolution, HasFile = hasFile
            });

            var countSql = $@"SELECT COUNT(*) FROM videos v INNER JOIN video_actors va ON v.id = va.video_id {VideoCardQuery.FileJoin} {where}";
            using (var countCmd = new SqliteCommand(countSql, conn))
            {
                foreach (var p in parameters) countCmd.Parameters.Add(new SqliteParameter(p.ParameterName, p.Value));
                var total = Convert.ToInt32(countCmd.ExecuteScalar());

                var sql = $@"
                    SELECT {VideoCardQuery.ColumnsWithSeries}
                    FROM videos v
                    INNER JOIN video_actors va ON v.id = va.video_id
                    {VideoCardQuery.FileJoin}
                    LEFT JOIN video_series s ON v.seriesid = s.id
                    {where}
                    ORDER BY {order}
                    LIMIT @pageSize OFFSET @offset";
                using var cmd = new SqliteCommand(sql, conn);
                foreach (var p in parameters) cmd.Parameters.Add(new SqliteParameter(p.ParameterName, p.Value));
                cmd.Parameters.Add(new SqliteParameter("@pageSize", pageSize));
                cmd.Parameters.Add(new SqliteParameter("@offset", offset));

                using var reader = cmd.ExecuteReader();
                var videos = new List<object>();
                while (reader.Read())
                {
                    videos.Add(VideoCardQuery.Map(reader));
                }

                return Ok(new { success = true, data = videos, total, page, pageSize });
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "获取演员影片失败");
            return StatusCode(500, new { success = false, message = Utils.Api.InternalErrorMessage });
        }
    }
    /// <summary>
    /// 把一位演员的图片目录同步进 actor_images。
    /// 只有界面上的「同步照片」会调它 —— 打开详情页不再扫盘，这就是这张表存在的全部理由。
    /// </summary>
    [HttpPost("{id}/images/sync")]
    public IActionResult SyncImages(string id)
    {
        try
        {
            using var conn = GetConnection();
            conn.Open();

            var posterDir = Utils.ImageIndex.PosterDir(conn);
            if (string.IsNullOrEmpty(posterDir))
                return Ok(new { success = false, message = "未配置艳图目录（系统设置 → 艳图目录）" });

            using (var exists = new SqliteCommand("SELECT COUNT(*) FROM actors WHERE id = @id", conn))
            {
                exists.Parameters.Add(new SqliteParameter("@id", id));
                if (Convert.ToInt32(exists.ExecuteScalar()) == 0)
                    return NotFound(new { success = false, message = "演员不存在" });
            }

            var stat = Utils.ImageIndex.SyncActor(conn, id, Path.Combine(posterDir, id));
            // 命名元组直接塞进响应会被序列化成 {}（ValueTuple 只有字段没有属性），显式摊开
            return Ok(new
            {
                success = true,
                data = new { stat.Added, stat.Updated, stat.Removed, stat.Total, primary = stat.Primary },
                message = StatMessage(stat)
            });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "同步演员图片失败");
            return StatusCode(500, new { success = false, message = Utils.Api.InternalErrorMessage });
        }
    }

    /// <summary>
    /// 手动上传一张演员照片：两个档案源都没有她、封面也裁不出脸的时候，这是唯一手动补图的入口。
    ///
    /// 目录和文件名都在服务端定：目录是艳图目录/{演员 ID}（与「同步照片」同一处，所以传完不需要再同步），
    /// 文件名按"上传-时刻-宽高"生成。浏览器给的原名一概不用——那东西能带 ../ 也能带 .php。
    /// 真实格式用 ImageSharp 从文件头认，认不出或不在 SafePath.IsImageFile 白名单里就拒收；
    /// 落盘先写 .tmp 再改名，中途失败不会在相册目录里留半个坏文件。
    /// 相册本来一张没有时，SyncActor 会挑一张设为主图（按文件名排序），所以空相册传第一张就直接当头像。
    /// </summary>
    [HttpPost("{id}/images/upload")]
    public async Task<IActionResult> UploadImage(string id, [FromForm] IFormFile? file)
    {
        const long MaxImageBytes = 20 * 1024 * 1024;

        try
        {
            if (file is null || file.Length == 0)
                return Ok(new { success = false, message = "没收到文件" });
            if (file.Length > MaxImageBytes)
                return Ok(new { success = false, message = $"图片太大（{file.Length / 1024 / 1024} MB，上限 {MaxImageBytes / 1024 / 1024} MB）" });

            using var conn = GetConnection();
            conn.Open();

            using (var exists = new SqliteCommand("SELECT COUNT(*) FROM actors WHERE id = @id", conn))
            {
                exists.Parameters.Add(new SqliteParameter("@id", id));
                if (Convert.ToInt32(exists.ExecuteScalar()) == 0)
                    return NotFound(new { success = false, message = "演员不存在" });
            }

            var posterDir = Utils.ImageIndex.PosterDir(conn);
            if (string.IsNullOrEmpty(posterDir))
                return Ok(new { success = false, message = "未配置艳图目录（系统设置 → 艳图目录）" });

            using var buffer = new MemoryStream();
            await file.CopyToAsync(buffer);

            string ext;
            int w = 0, h = 0;
            try
            {
                buffer.Position = 0;
                using var img = await SixLabors.ImageSharp.Image.LoadAsync(buffer);
                w = img.Width;
                h = img.Height;
                ext = img.Metadata.DecodedImageFormat?.Name switch
                {
                    "JPEG" => ".jpg",
                    "PNG" => ".png",
                    "WebP" => ".webp",
                    "GIF" => ".gif",
                    "Bitmap" => ".bmp",
                    _ => ""
                };
            }
            catch (SixLabors.ImageSharp.ImageFormatException)
            {
                return Ok(new { success = false, message = "这个文件不是能认出来的图片" });
            }

            if (!Utils.SafePath.IsImageFile(ext))
                return Ok(new { success = false, message = "图片格式不支持，只收 jpg / png / webp / gif / bmp" });

            var dir = Path.Combine(posterDir, id);
            Directory.CreateDirectory(dir);

            // 名字里只到秒，同一秒传两张会撞，撞了就补序号
            var stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss");
            var fileName = $"上传-{stamp}-{w}x{h}{ext}";
            for (var n = 2; System.IO.File.Exists(Path.Combine(dir, fileName)); n++)
                fileName = $"上传-{stamp}-{w}x{h}-{n}{ext}";
            if (Utils.SafePath.AsFileName(fileName) is null)
                return Ok(new { success = false, message = "生成的文件名不合法" });

            var target = Path.Combine(dir, fileName);
            var temp = target + ".tmp";
            try
            {
                await System.IO.File.WriteAllBytesAsync(temp, buffer.ToArray());
                System.IO.File.Move(temp, target, overwrite: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                TryDelete(temp);
                _logger.LogError(ex, "写入演员照片失败 actor={Id} dir={Dir}", id, dir);
                return Ok(new { success = false, message = $"写入图片目录失败：{ex.Message}" });
            }

            var stat = Utils.ImageIndex.SyncActor(conn, id, dir);
            return Ok(new
            {
                success = true,
                data = new { fileName, total = stat.Total, primary = stat.Primary },
                message = $"已上传 {fileName}，相册共 {stat.Total} 张"
            });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "上传演员照片失败");
            return StatusCode(500, new { success = false, message = Utils.Api.InternalErrorMessage });
        }
    }

    /// <summary>
    /// 一次同步全部演员：把艳图目录下的子目录逐个对一遍（目录名就是演员 ID）。
    /// 根目录不存在时直接报错返回、一个字都不写 —— 挂载卷暂时没挂上时，
    /// "按差集删除"会把整张表清空，而照片元数据一旦丢了只能重扫。
    /// </summary>
    [HttpPost("images/sync")]
    public IActionResult SyncAllImages()
    {
        try
        {
            using var conn = GetConnection();
            conn.Open();

            var posterDir = Utils.ImageIndex.PosterDir(conn);
            if (string.IsNullOrEmpty(posterDir))
                return Ok(new { success = false, message = "未配置艳图目录（系统设置 → 艳图目录）" });
            if (!Directory.Exists(posterDir))
                return Ok(new { success = false, message = $"艳图目录不存在：{posterDir}" });

            var actorIds = new HashSet<string>(StringComparer.Ordinal);
            using (var read = new SqliteCommand("SELECT id FROM actors", conn))
            using (var reader = read.ExecuteReader())
            {
                while (reader.Read()) actorIds.Add(reader.GetString(0));
            }

            var added = 0; var updated = 0; var removed = 0; var scanned = 0;
            var visited = new HashSet<string>(StringComparer.Ordinal);

            foreach (var dir in Directory.GetDirectories(posterDir).OrderBy(x => x, StringComparer.Ordinal))
            {
                // default/ 是艳图页自己的图池，不是哪位演员
                var id = Path.GetFileName(dir);
                if (!actorIds.Contains(id)) continue;

                visited.Add(id);
                var stat = Utils.ImageIndex.SyncActor(conn, id, dir);
                added += stat.Added;
                updated += stat.Updated;
                removed += stat.Removed;
                scanned++;
            }

            // 整个目录被人删掉的演员：只有走到这一步才说明根目录确实可读，差集删除才是安全的
            var stale = new List<string>();
            using (var read = new SqliteCommand("SELECT DISTINCT actor_id FROM actor_images", conn))
            using (var reader = read.ExecuteReader())
            {
                while (reader.Read())
                {
                    var id = reader.GetString(0);
                    if (!visited.Contains(id)) stale.Add(id);
                }
            }

            foreach (var id in stale)
            {
                using var del = new SqliteCommand("DELETE FROM actor_images WHERE actor_id = @id", conn);
                del.Parameters.Add(new SqliteParameter("@id", id));
                removed += del.ExecuteNonQuery();
            }

            var data = new { actors = scanned, added, updated, removed, stale = stale.Count };
            return Ok(new { success = true, data, message = $"扫了 {scanned} 位演员：新增 {added}、更新 {updated}、移除 {removed}" });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "批量同步演员图片失败");
            return StatusCode(500, new { success = false, message = Utils.Api.InternalErrorMessage });
        }
    }

    /// <summary>
    /// 给一位演员补档：头像 + 资料一次问完。
    /// 原先「抓头像」「抓资料」是两个按钮两次请求，而两个按钮查的是同一份档案 ——
    /// 分开点等于往同一个站点问两遍，所以合成一个入口（Want.All）。
    /// src 不传时走 av-wiki：老书签和老脚本不能因为加了第二个源就改行为。
    /// </summary>
    [HttpPost("{id}/meta/fetch")]
    public Task<IActionResult> FetchMeta(string id, [FromQuery] string? src, CancellationToken ct)
        => FetchOne(id, Services.Want.All, src, ct, "补全演员资料");

    private async Task<IActionResult> FetchOne(
        string id, Services.Want want, string? srcKey, CancellationToken ct, string logTag)
    {
        try
        {
            var scraper = _sources.GetValueOrDefault(
                string.IsNullOrWhiteSpace(srcKey) ? "avwiki" : srcKey.Trim());
            if (scraper is null)
                return Ok(new { success = false, message = $"没有这个抓取来源：{srcKey}" });

            using var conn = GetConnection();
            conn.Open();

            var posterDir = Utils.ImageIndex.PosterDir(conn);
            if (string.IsNullOrEmpty(posterDir))
                return Ok(new { success = false, message = "未配置艳图目录（系统设置 → 艳图目录）" });

            var res = await _job.FetchOneAsync(scraper, conn, id, posterDir, want, ct);
            return Ok(new { success = res.Ok, message = res.Message });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "{Tag}失败", logTag);
            return StatusCode(500, new { success = false, message = Utils.Api.InternalErrorMessage });
        }
    }

    /// <summary>
    /// 启动全站抓取：立刻返回，进度靠 GET /scrape/status 轮询。
    /// 这是小时级的活，放在请求里跑的话前端一离开页面就断了，所以挪到服务端。
    /// what = avatar | profile | all，同一时刻只允许一个任务在跑。
    /// </summary>
    [HttpPost("scrape/fetch")]
    public IActionResult StartScrape([FromBody] ScrapeRequest? request)
    {
        var (started, message) = _job.Start(Parse(request?.What), request?.Src);
        return Ok(new { success = started, message, data = _job.Status() });
    }

    /// <summary>当前进度。没跑过也返回一份全零，前端好统一处理</summary>
    [HttpGet("scrape/status")]
    public IActionResult ScrapeStatus() => Ok(new { success = true, data = _job.Status() });

    /// <summary>请求停止：正在处理的那一位会做完，然后任务收尾</summary>
    [HttpDelete("scrape/fetch")]
    public IActionResult StopScrape()
    {
        if (!_job.IsRunning) return Ok(new { success = false, message = "当前没有在跑的抓取任务" });
        _job.Stop();
        return Ok(new { success = true, message = "正在停止…", data = _job.Status() });
    }

    private static Services.Want Parse(string? what) => what?.ToLowerInvariant() switch
    {
        "avatar" => Services.Want.Avatar,
        "profile" => Services.Want.Profile,
        _ => Services.Want.All
    };


    /// <summary>
    /// 指定某张图为演员的主图（列表页那张脸）。
    /// 先全清再置一：部分唯一索引不允许同时有两张，单条 UPDATE 会撞约束。
    /// </summary>
    [HttpPut("{id}/image/primary")]
    public IActionResult SetPrimaryImage(string id, [FromBody] PrimaryImageRequest request)
    {
        try
        {
            var fileName = Utils.SafePath.AsFileName(request.FileName);
            if (fileName is null)
                return Ok(new { success = false, message = "文件名不合法" });

            using var conn = GetConnection();
            conn.Open();

            using var tx = conn.BeginTransaction();
            using (var clear = new SqliteCommand("UPDATE actor_images SET is_primary = 0 WHERE actor_id = @id", conn, tx))
            {
                clear.Parameters.Add(new SqliteParameter("@id", id));
                clear.ExecuteNonQuery();
            }

            int hit;
            using (var set = new SqliteCommand(
                       "UPDATE actor_images SET is_primary = 1 WHERE actor_id = @id AND file_name = @file", conn, tx))
            {
                set.Parameters.Add(new SqliteParameter("@id", id));
                set.Parameters.Add(new SqliteParameter("@file", fileName));
                hit = set.ExecuteNonQuery();
            }

            // 影响行数为 0 说明这张图不在表里（没同步过或已删），回滚让主图保持原样
            if (hit == 0)
            {
                tx.Rollback();
                return Ok(new { success = false, message = "这张图片还没同步进库" });
            }

            tx.Commit();
            return Ok(new { success = true, message = "已设为头像" });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "设置演员主图失败");
            return StatusCode(500, new { success = false, message = Utils.Api.InternalErrorMessage });
        }
    }

    /// <summary>
    /// 从她**出演影片的封面**截一张正方形当头像。
    ///
    /// 为什么要这一手：两个抓像通道（avwiki / laoshi）覆盖不到的人确实存在，而她主演影片的
    /// 封面本来就是她的照片——只是竖版海报不能直接当头像：列表页是 60px 圆框、object-fit: cover
    /// 居中裁，脸会被切掉。这里按调用方选定的位置裁出正方形，落进演员目录。
    ///
    /// x/y 是裁切窗口在两个轴上的位置（0~1，与 CSS object-position 同式：
    /// 偏移 = (原图边长 - 裁框边长) × 比例），所以前端那个方框预览看到的就是落盘的图。
    /// 默认 y=0.18 沿用列表页 --avatar-focus 的"往上偏"惯例——竖海报的脸通常在上三分之一。
    ///
    /// 截出来的图作为一条候选进 actor_images 并设为主图；原来的图还在相册里，不满意可在相册切回去。
    /// </summary>
    [HttpPost("{id}/avatar/from-cover")]
    public IActionResult AvatarFromCover(string id, [FromBody] CoverCropRequest request)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(request.VideoId))
                return Ok(new { success = false, message = "没说截哪部片的封面" });

            var x = ClampRatio(request.X, 0.5);
            var y = ClampRatio(request.Y, 0.18);
            // 裁框边长占"原图短边"的比例。封面动辄 800×1200，只能整块裁正方形时，
            // 脸在图里就占几个像素——缩放（框缩小）才是截到合适尺寸的那一半能力
            var zoom = request.Zoom is double z && double.IsFinite(z) ? Math.Clamp(z, 0.15, 1) : 1;

            using var conn = GetConnection();
            conn.Open();

            using (var check = new SqliteCommand("SELECT 1 FROM actors WHERE id = @id", conn))
            {
                check.Parameters.Add(new SqliteParameter("@id", id));
                if (check.ExecuteScalar() is null)
                    return Ok(new { success = false, message = "演员不存在" });
            }

            // 封面必须是**她出演过**的那部：界面上只能从她的片里选，这里再挡一道直接打接口的
            string? coverPath;
            string code;
            using (var find = new SqliteCommand(@"
                SELECT v.cover_path, v.code FROM videos v
                JOIN video_actors va ON va.video_id = v.id
                WHERE v.id = @vid AND va.actor_id = @aid", conn))
            {
                find.Parameters.Add(new SqliteParameter("@vid", request.VideoId));
                find.Parameters.Add(new SqliteParameter("@aid", id));
                using var reader = find.ExecuteReader();
                if (!reader.Read())
                    return Ok(new { success = false, message = "她名下没有这部片" });
                coverPath = reader["cover_path"] == DBNull.Value ? null : reader["cover_path"].ToString();
                code = reader["code"] == DBNull.Value || string.IsNullOrWhiteSpace(reader["code"].ToString())
                    ? request.VideoId
                    : reader["code"].ToString()!;
            }

            if (string.IsNullOrWhiteSpace(coverPath) || !System.IO.File.Exists(coverPath))
                return Ok(new { success = false, message = "这部片没有封面文件" });

            var posterDir = Utils.ImageIndex.PosterDir(conn);
            if (string.IsNullOrWhiteSpace(posterDir))
                return Ok(new { success = false, message = "没有演员图片目录（设置里的艳图目录）" });

            var dir = Path.Combine(posterDir, id);
            Directory.CreateDirectory(dir);

            // 文件名带位置与缩放（都按 1% 步进）：同一部片同一个框重截就覆盖，
            // 微调滑块不会攒出一堆近似重复的图
            var fileName = $"封面截取-{SanitizeFileName(code)}-{(int)Math.Round(x * 100)}x{(int)Math.Round(y * 100)}z{(int)Math.Round(zoom * 100)}.jpg";
            var target = Path.Combine(dir, fileName);
            var temp = target + ".tmp";
            int side;
            try
            {
                using (var img = Image.Load(coverPath))
                {
                    // 基准是原图短边：正方形窗口最大就只能到短边，zoom 在此基础上再缩小
                    var full = Math.Min(img.Width, img.Height);
                    side = Math.Max(48, (int)Math.Round(full * zoom));
                    var ox = (int)Math.Round((img.Width - side) * x);
                    var oy = (int)Math.Round((img.Height - side) * y);
                    img.Mutate(m => m.Crop(new Rectangle(ox, oy, side, side)));
                    img.SaveAsJpeg(temp, new SixLabors.ImageSharp.Formats.Jpeg.JpegEncoder { Quality = 92 });
                }
                System.IO.File.Move(temp, target, overwrite: true);
            }
            catch (Exception ex) when (ex is SixLabors.ImageSharp.ImageFormatException or IOException)
            {
                TryDelete(temp);
                _logger.LogWarning(ex, "封面截图失败 actor={Id} cover={Cover}", id, coverPath);
                return Ok(new { success = false, message = "封面读不出来（格式不支持或文件损坏）" });
            }

            Utils.ImageIndex.SyncActor(conn, id, dir);

            // 设为主图：与 PUT image/primary 同一套事务（先全清再置位），同步没认到这张就回滚
            using (var tx = conn.BeginTransaction())
            {
                using (var clear = new SqliteCommand("UPDATE actor_images SET is_primary = 0 WHERE actor_id = @id", conn, tx))
                {
                    clear.Parameters.Add(new SqliteParameter("@id", id));
                    clear.ExecuteNonQuery();
                }
                using var set = new SqliteCommand(
                    "UPDATE actor_images SET is_primary = 1 WHERE actor_id = @id AND file_name = @file", conn, tx);
                set.Parameters.Add(new SqliteParameter("@id", id));
                set.Parameters.Add(new SqliteParameter("@file", fileName));
                if (set.ExecuteNonQuery() == 0)
                {
                    tx.Rollback();
                    return Ok(new { success = false, message = "截图已存进相册，但没能设成头像" });
                }
                tx.Commit();
            }

            return Ok(new
            {
                success = true,
                fileName,
                side,
                message = $"已从「{code}」的封面截出 {side}×{side} 并设为头像"
            });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "从封面截取演员头像失败 actor={Id}", id);
            return StatusCode(500, new { success = false, message = Utils.Api.InternalErrorMessage });
        }
    }

    /// <summary>裁切位置：缺省或越界一律收到 0~1；缺省用列表页头像那个"往上偏"的 0.18</summary>
    private static double ClampRatio(double? raw, double fallback)
        => raw is null || !double.IsFinite(raw.Value) ? fallback : Math.Clamp(raw.Value, 0, 1);

    /// <summary>番号要进文件名：去掉路径分隔符与非法字符（正常番号本来就是 A-Z0-9-_）</summary>
    private static string SanitizeFileName(string raw)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var cleaned = new string(raw.Where(c => !invalid.Contains(c)).ToArray()).Trim();
        return cleaned.Length == 0 ? "无番号" : cleaned;
    }

    private static void TryDelete(string path)
    {
        // File 在这个类里被 ControllerBase.File 占了名，写全（临时文件删不掉不影响正确性）
        try { if (System.IO.File.Exists(path)) System.IO.File.Delete(path); } catch { /* 忽略 */ }
    }

    /// <summary>
    /// 删掉这位演员的一张图片：库里的行，默认连磁盘上的文件一起删。
    ///
    /// 为什么要能删文件：抓像通道会把抓错的、糊的、甚至是别人家的照片落进目录。
    /// 只删库里那一行没有用——下次点「同步照片」扫盘又把它加回来，看起来像"删不掉"。
    /// deleteFile=false 才是"只从库里摘掉、文件留在盘上"（人想临时藏起来时用）。
    ///
    /// 删的正好是当前主图时，顺手把剩下的任意一张设成主图，不留"有照片却没头像"的空档。
    /// </summary>
    [Utils.AdminToken]
    [HttpDelete("{id}/image")]
    public IActionResult DeleteActorImage(
        string id, [FromQuery] string? fileName = null, [FromQuery] bool deleteFile = true)
    {
        try
        {
            var name = Utils.SafePath.AsFileName(fileName);
            if (name is null)
                return Ok(new { success = false, message = "文件名不合法" });

            using var conn = GetConnection();
            conn.Open();

            using (var check = new SqliteCommand("SELECT 1 FROM actors WHERE id = @id", conn))
            {
                check.Parameters.Add(new SqliteParameter("@id", id));
                if (check.ExecuteScalar() is null)
                    return Ok(new { success = false, message = "演员不存在" });
            }

            if (!ImageKnown(conn, id, name))
                return Ok(new { success = false, message = "这张图不在库里" });

            bool wasPrimary;
            using (var q = new SqliteCommand(
                       "SELECT is_primary FROM actor_images WHERE actor_id = @id AND file_name = @file", conn))
            {
                q.Parameters.Add(new SqliteParameter("@id", id));
                q.Parameters.Add(new SqliteParameter("@file", name));
                wasPrimary = Convert.ToInt32(q.ExecuteScalar() ?? 0) == 1;
            }

            var posterDir = Utils.ImageIndex.PosterDir(conn);
            var path = string.IsNullOrWhiteSpace(posterDir) ? null : Path.Combine(posterDir, id, name);
            // 只允许删这位演员自己目录里的那一个文件：路径必须在 posterDir/<演员ID>/ 之内
            if (path is not null && !Utils.SafePath.IsInside(path, Path.Combine(posterDir!, id)))
                path = null;

            var fileRemoved = false;
            var fileMissing = false;
            if (deleteFile && path is not null)
            {
                try
                {
                    if (System.IO.File.Exists(path))
                    {
                        System.IO.File.Delete(path);
                        fileRemoved = true;
                    }
                    else fileMissing = true;
                }
                catch (Exception ex)
                {
                    // 文件删不动（挂载卷只读、被占用）就别动库：否则行删了文件还在，
                    // 下次同步它又回来了，看起来像"删除失败但没报错"
                    _logger.LogWarning(ex, "删除演员图片文件失败 actor={Id} file={File}", id, path);
                    return Ok(new { success = false, message = "文件删不掉（磁盘只读或被占用），库里那张也没动" });
                }
            }

            using (var del = new SqliteCommand(
                       "DELETE FROM actor_images WHERE actor_id = @id AND file_name = @file", conn))
            {
                del.Parameters.Add(new SqliteParameter("@id", id));
                del.Parameters.Add(new SqliteParameter("@file", name));
                del.ExecuteNonQuery();
            }

            var rePicked = false;
            if (wasPrimary)
            {
                string? next = null;
                using (var q = new SqliteCommand(
                           "SELECT file_name FROM actor_images WHERE actor_id = @id ORDER BY is_primary DESC, file_name LIMIT 1", conn))
                {
                    q.Parameters.Add(new SqliteParameter("@id", id));
                    next = q.ExecuteScalar()?.ToString();
                }
                if (next is not null)
                {
                    using var set = new SqliteCommand(
                        "UPDATE actor_images SET is_primary = 1 WHERE actor_id = @id AND file_name = @file", conn);
                    set.Parameters.Add(new SqliteParameter("@id", id));
                    set.Parameters.Add(new SqliteParameter("@file", next));
                    set.ExecuteNonQuery();
                    rePicked = true;
                }
            }

            var bits = new List<string> { deleteFile ? (fileRemoved ? "文件和记录都删了" : "记录已删") : "已从库里摘掉，文件留在磁盘上" };
            if (fileMissing) bits.Add("磁盘上本来就没有这个文件");
            if (rePicked) bits.Add("头像改用剩下的另一张");
            else if (wasPrimary) bits.Add("这位演员现在没有头像图了");

            return Ok(new { success = true, message = string.Join("；", bits) });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "删除演员图片失败 actor={Id}", id);
            return StatusCode(500, new { success = false, message = Utils.Api.InternalErrorMessage });
        }
    }

    private static string StatMessage((int Added, int Updated, int Removed, int Total, string? Primary) stat)
        => $"新增 {stat.Added}、更新 {stat.Updated}、移除 {stat.Removed}，共 {stat.Total} 张";

    /// <summary>相册用：主图排最前，顺序稳定，翻页时才不会跳</summary>
    private static List<object> ReadImages(SqliteConnection conn, string actorId)
    {
        var list = new List<object>();
        using var cmd = new SqliteCommand(
            @"SELECT file_name, is_primary, IFNULL(width, 0), IFNULL(height, 0), size
              FROM actor_images WHERE actor_id = @id ORDER BY is_primary DESC, file_name", conn);
        cmd.Parameters.Add(new SqliteParameter("@id", actorId));
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
            list.Add(new
            {
                fileName = reader.GetString(0),
                primary = reader.GetInt32(1) == 1,
                width = reader.GetInt32(2),
                height = reader.GetInt32(3),
                size = reader.GetInt64(4)
            });
        return list;
    }

    /// <summary>
    /// 演员图片原图。列表来自 actor_images（不再扫盘），字节仍从挂载卷直读。
    /// </summary>
    [HttpGet("{id}/poster/{fileName}")]
    public IActionResult GetPoster(string id, string fileName)
    {
        try
        {
            var safeFileName = Utils.SafePath.AsFileName(fileName);
            var safeId = Utils.SafePath.AsFileName(id);
            if (safeFileName is null || safeId is null || !Utils.SafePath.IsImageFile(safeFileName))
                return NotFound();

            using var conn = GetConnection();
            conn.Open();
            var posterDir = Utils.ImageIndex.PosterDir(conn);
            if (string.IsNullOrEmpty(posterDir)) return NotFound();

            if (!ImageKnown(conn, safeId, safeFileName)) return NotFound();

            var filePath = Path.Combine(posterDir, safeId, safeFileName);
            if (!Utils.SafePath.IsInside(filePath, posterDir)) return NotFound();

            var result = Utils.CachedFile.TryServe(this, filePath);
            if (result is not null) return result;

            return NotFound();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "获取海报图片失败");
            return StatusCode(500, new { success = false, message = Utils.Api.InternalErrorMessage });
        }
    }

    /// <summary>
    /// 缩略图：s=160 给列表页头像，m=400 给详情页相册。
    /// 只认表里有的文件名 —— 表就是白名单，没同步过的路径一律 404。
    /// </summary>
    [HttpGet("{id}/thumb/{size}/{fileName}")]
    public IActionResult GetThumb(string id, string size, string fileName)
    {
        try
        {
            var safeFileName = Utils.SafePath.AsFileName(fileName);
            var safeId = Utils.SafePath.AsFileName(id);
            var width = Utils.Thumbs.WidthOf(size);
            if (safeFileName is null || safeId is null || width == 0 || !Utils.SafePath.IsImageFile(safeFileName))
                return NotFound();

            using var conn = GetConnection();
            conn.Open();
            var posterDir = Utils.ImageIndex.PosterDir(conn);
            if (string.IsNullOrEmpty(posterDir)) return NotFound();
            if (!ImageKnown(conn, safeId, safeFileName)) return NotFound();

            var source = Path.Combine(posterDir, safeId, safeFileName);
            if (!Utils.SafePath.IsInside(source, posterDir)) return NotFound();

            var thumb = Utils.Thumbs.Ensure(source, Utils.Thumbs.CacheRoot(_config, _db.GetDbPath()),
                safeId, safeFileName, width, out var sw, out var sh);
            if (thumb is null)
                // 解码不了的（损坏或没编进来的格式）退回原图，页面至少还有东西可看
                return Utils.CachedFile.TryServe(this, source) ?? NotFound();

            if (sw > 0)
            {
                // 顺手回填宽高：前端靠它预留画框，不用每张都解码一次。只在缺失时写，避免每次命中都产生写操作
                using var back = new SqliteCommand(
                    "UPDATE actor_images SET width = @w, height = @h WHERE actor_id = @id AND file_name = @file AND width IS NULL",
                    conn);
                back.Parameters.Add(new SqliteParameter("@w", sw));
                back.Parameters.Add(new SqliteParameter("@h", sh));
                back.Parameters.Add(new SqliteParameter("@id", safeId));
                back.Parameters.Add(new SqliteParameter("@file", safeFileName));
                back.ExecuteNonQuery();
            }

            return Utils.CachedFile.TryServe(this, thumb.Value.Path, "image/webp") ?? NotFound();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "生成演员缩略图失败");
            return StatusCode(500, new { success = false, message = Utils.Api.InternalErrorMessage });
        }
    }

    /// <summary>这张图片是否已经同步进表（并且属于这位演员）</summary>
    private static bool ImageKnown(SqliteConnection conn, string actorId, string fileName)
    {
        using var cmd = new SqliteCommand(
            "SELECT 1 FROM actor_images WHERE actor_id = @id AND file_name = @file", conn);
        cmd.Parameters.Add(new SqliteParameter("@id", actorId));
        cmd.Parameters.Add(new SqliteParameter("@file", fileName));
        return cmd.ExecuteScalar() is not null;
    }

    /// <summary>
    /// 出生日期只收 YYYY / YYYY-MM / YYYY-MM-DD 三种写法，其余一律当没填。
    /// 抓取来的是这三种，手工填也限定这三种——不引日期库做"智能解析"，
    /// 猜错年份比留空更难发现。
    /// </summary>
    private static string? NormalizeBirthdate(string? raw)
    {
        var v = raw?.Trim();
        if (string.IsNullOrEmpty(v)) return null;
        return System.Text.RegularExpressions.Regex.IsMatch(v, @"^\d{4}(-\d{2}(-\d{2})?)?$") ? v : null;
    }

    /// <summary>列表与详情都用 GROUP_CONCAT 一次带出别名，避免每行再查一次</summary>
    private static List<string> SplitAliases(object? value)
    {
        var raw = value is null or DBNull ? null : value.ToString();
        if (string.IsNullOrEmpty(raw)) return new List<string>();
        // 分隔符是 char(31)：别名里可能出现逗号，不会出现单元分隔符
        return raw.Split((char)31, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();
    }

    /// <summary>整组替换：先清后写，规则与迁移共用 Utils.Aliases</summary>
    private void SaveAliases(SqliteConnection conn, string actorId, string? name, List<string>? raw)
    {
        var aliases = Utils.Aliases.Normalize(raw, name);

        using var tx = conn.BeginTransaction();
        using (var del = new SqliteCommand("DELETE FROM actor_aliases WHERE actor_id = @id", conn, tx))
        {
            del.Parameters.Add(new SqliteParameter("@id", actorId));
            del.ExecuteNonQuery();
        }

        foreach (var alias in aliases)
        {
            using var ins = new SqliteCommand(
                "INSERT OR IGNORE INTO actor_aliases (actor_id, alias) VALUES (@id, @alias)", conn, tx);
            ins.Parameters.Add(new SqliteParameter("@id", actorId));
            ins.Parameters.Add(new SqliteParameter("@alias", alias));
            ins.ExecuteNonQuery();
        }

        tx.Commit();
    }

    /// <summary>列表里用 GROUP_CONCAT 一次带出：条目间 char(30)，kind 与 url 间 char(31)</summary>
    private static List<object> SplitLinks(object? value)
    {
        var raw = value is null or DBNull ? null : value.ToString();
        if (string.IsNullOrEmpty(raw)) return new List<object>();

        return raw.Split((char)30, StringSplitOptions.RemoveEmptyEntries)
            .Select((entry) => entry.Split((char)31, 2))
            .Where((parts) => parts.Length == 2 && parts[1].Length > 0)
            .Select((parts) => (object)new { kind = parts[0], url = parts[1] })
            .ToList();
    }

    /// <summary>详情单独查一次即可，不必走列表那套 GROUP_CONCAT 编码</summary>
    private static List<object> ReadLinks(SqliteConnection conn, string actorId)
    {
        var list = new List<object>();
        using var cmd = new SqliteCommand(
            "SELECT kind, url FROM actor_links WHERE actor_id = @id ORDER BY kind, url", conn);
        cmd.Parameters.Add(new SqliteParameter("@id", actorId));
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
            list.Add(new { kind = reader.GetString(0), url = reader.GetString(1) });
        return list;
    }

    /// <summary>整组替换；非法 scheme、超长、重复的地址在这里被丢掉</summary>
    private void SaveLinks(SqliteConnection conn, string actorId, List<Utils.ActorLink>? raw)
    {
        var links = Utils.Links.Normalize(raw);

        using var tx = conn.BeginTransaction();
        using (var del = new SqliteCommand("DELETE FROM actor_links WHERE actor_id = @id", conn, tx))
        {
            del.Parameters.Add(new SqliteParameter("@id", actorId));
            del.ExecuteNonQuery();
        }

        foreach (var link in links)
        {
            using var ins = new SqliteCommand(
                "INSERT INTO actor_links (id, actor_id, kind, url) VALUES (@id, @actorId, @kind, @url)", conn, tx);
            ins.Parameters.Add(new SqliteParameter("@id", Guid.NewGuid().ToString("N").ToUpper()));
            ins.Parameters.Add(new SqliteParameter("@actorId", actorId));
            ins.Parameters.Add(new SqliteParameter("@kind", link.Kind));
            ins.Parameters.Add(new SqliteParameter("@url", link.Url));
            ins.ExecuteNonQuery();
        }

        tx.Commit();
    }
}

public class AddActorRequest
{
    [JsonPropertyName("name")]
    public string Name { get; set; } = "";
    [JsonPropertyName("aliases")]
    public List<string>? Aliases { get; set; }
    [JsonPropertyName("links")]
    public List<Utils.ActorLink>? Links { get; set; }
    [JsonPropertyName("country")]
    public string? Country { get; set; }
    [JsonPropertyName("bio")]
    public string? Bio { get; set; }
    [JsonPropertyName("birthdate")]
    public string? Birthdate { get; set; }
}

/// <summary>把哪张图设为演员主图（列表页那张脸）</summary>
public class PrimaryImageRequest
{
    [JsonPropertyName("fileName")]
    public string? FileName { get; set; }
}

/// <summary>从封面截头像：哪部片的封面 + 裁切窗口位置 x/y（0~1，与 CSS object-position 同式）+ 缩放 zoom（0.15~1，占原图短边的比例）</summary>
public class CoverCropRequest
{
    [JsonPropertyName("videoId")]
    public string? VideoId { get; set; }

    [JsonPropertyName("x")]
    public double? X { get; set; }

    [JsonPropertyName("y")]
    public double? Y { get; set; }

    [JsonPropertyName("zoom")]
    public double? Zoom { get; set; }
}

/// <summary>批量抓取的范围：avatar 只补头像、profile 只补生日与简介、all 一次查档把缺的都补上</summary>
public class ScrapeRequest
{
    [JsonPropertyName("what")]
    public string? What { get; set; }
    /// <summary>抓哪个档案源：avwiki（默认）· laoshi</summary>
    [JsonPropertyName("src")]
    public string? Src { get; set; }
}

/// <summary>合并重复演员：from 并进 to，to 是活下来的那个名字</summary>
public class MergeActorsRequest
{
    [JsonPropertyName("from")]
    public string? From { get; set; }
    [JsonPropertyName("to")]
    public string? To { get; set; }
}

public class UpdateActorRequest
{
    [JsonPropertyName("name")]
    public string? Name { get; set; }
    [JsonPropertyName("aliases")]
    public List<string>? Aliases { get; set; }
    [JsonPropertyName("links")]
    public List<Utils.ActorLink>? Links { get; set; }
    [JsonPropertyName("country")]
    public string? Country { get; set; }
    [JsonPropertyName("bio")]
    public string? Bio { get; set; }
    [JsonPropertyName("birthdate")]
    public string? Birthdate { get; set; }
}
