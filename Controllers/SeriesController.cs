using ckapi.Services;
using ckapi.Models;
using ckapi.Utils;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.Sqlite;

namespace ckapi.Controllers;

/// <summary>
/// 影视系列相关接口
/// </summary>
[ApiController]
[Route("api/[controller]")]
public class SeriesController : ControllerBase
{
    private readonly ILogger<SeriesController> _logger;
    private readonly SQLiteHelper _db;
    private readonly IConfiguration _config;

    public SeriesController(ILogger<SeriesController> logger, SQLiteHelper db, IConfiguration config)
    {
        _logger = logger;
        _db = db;
        _config = config;
    }

    private SqliteConnection GetConnection()
    {
        return new SqliteConnection(_config.GetConnectionString("DefaultConnection"));
    }

    /// <summary>
    /// 获取系列列表
    /// </summary>
    [HttpGet]
    public IActionResult GetSeriesList([FromQuery] int page = 1, [FromQuery] int pageSize = 20, [FromQuery] string? country = null, [FromQuery] string? keyword = null,
        [FromQuery] string? sortBy = null)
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
                "name" => "s.name ASC",
                "likecount" => "like_count DESC",
                "videocount" => "video_count DESC",
                _ => "like_count DESC"
            };
            // 并列行按 id 收尾，保证翻页结果稳定
            orderBy += ", s.id ASC";

            if (!string.IsNullOrEmpty(country))
            {
                whereClause += " AND country = @country";
                parameters.Add(new SqliteParameter("@country", country));
            }

            if (!string.IsNullOrEmpty(keyword))
            {
                whereClause += $" AND (name LIKE @keyword{Utils.Like.EscapeClause} OR alias LIKE @keyword{Utils.Like.EscapeClause})";
                parameters.Add(new SqliteParameter("@keyword", Utils.Like.Contains(keyword)));
            }

            var countSql = $"SELECT COUNT(*) FROM video_series s {whereClause}";
            var total = Convert.ToInt32(_db.ExecuteScalar(countSql, parameters.ToArray()));

            var sql = $@"
                SELECT s.*, 
                       (SELECT COUNT(*) FROM videos v WHERE v.seriesid = s.id) as video_count,
                       (SELECT COUNT(*) FROM video_likes vl JOIN videos v ON vl.video_id = v.id WHERE v.seriesid = s.id) as like_count,
                       /* 未加载 = 默认版本那一行没有文件（v11：文件层在 video_files，一部片可能有多个版本） */
                       (SELECT COUNT(*) FROM videos v {VideoCardQuery.FileJoin}
                          WHERE v.seriesid = s.id AND IFNULL(df.file_size, 0) = 0) as unloaded_count
                FROM video_series s
                {whereClause}
                ORDER BY " + orderBy + @"
                LIMIT @pageSize OFFSET @offset";
            parameters.Add(new SqliteParameter("@pageSize", pageSize));
            parameters.Add(new SqliteParameter("@offset", offset));

            var dt = _db.ExecuteDataTable(sql, parameters.ToArray());
            var series = new List<VideoSeries>();
            foreach (System.Data.DataRow row in dt.Rows)
            {
                series.Add(new VideoSeries
                {
                    Id = row["id"]?.ToString(),
                    Name = row["name"]?.ToString(),
                    Alias = row["alias"]?.ToString(),
                    Link = row["link"]?.ToString(),
                    Country = row["country"]?.ToString(),
                    CTime = row["ctime"]?.ToString(),
                    UTime = row["utime"]?.ToString(),
                    VideoCount = row["video_count"] != DBNull.Value ? Convert.ToInt32(row["video_count"]) : 0,
                    LikeCount = row["like_count"] != DBNull.Value ? Convert.ToInt32(row["like_count"]) : 0,
                    UnloadedCount = row["unloaded_count"] != DBNull.Value ? Convert.ToInt32(row["unloaded_count"]) : 0
                });
            }

            return Ok(new { success = true, data = series, total, page, pageSize });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "获取系列列表失败");
            return Ok(new { success = false, message = "获取系列列表失败" });
        }
    }

    /// <summary>
    /// 获取系列详情
    /// </summary>
    [HttpGet("{id}")]
    public IActionResult GetSeries(string id)
    {
        try
        {
            var sql = @"SELECT s.*, 
                        (SELECT COUNT(*) FROM video_likes vl JOIN videos v ON vl.video_id = v.id WHERE v.seriesid = s.id) as like_count
                        FROM video_series s WHERE s.id = @id";
            var dt = _db.ExecuteDataTable(sql, new SqliteParameter("@id", id));
            if (dt.Rows.Count == 0)
            {
                return Ok(new { success = false, message = "系列不存在" });
            }

            var row = dt.Rows[0];
            var series = new VideoSeries
            {
                Id = row["id"]?.ToString(),
                Name = row["name"]?.ToString(),
                Alias = row["alias"]?.ToString(),
                Link = row["link"]?.ToString(),
                Country = row["country"]?.ToString(),
                CTime = row["ctime"]?.ToString(),
                UTime = row["utime"]?.ToString(),
                LikeCount = row["like_count"] != DBNull.Value ? Convert.ToInt32(row["like_count"]) : 0
            };

            return Ok(new { success = true, data = series });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "获取系列详情失败");
            return Ok(new { success = false, message = "获取系列详情失败" });
        }
    }

    /// <summary>
    /// 获取系列下的影片
    /// </summary>
    [HttpGet("{id}/videos")]
    public IActionResult GetSeriesVideos(string id, [FromQuery] int page = 1, [FromQuery] int pageSize = 20,
        [FromQuery] string? subtitle = null, [FromQuery] string? watermark = null,
        [FromQuery] string? resolution = null, [FromQuery] bool? hasFile = null)
    {
        try
        {
            page = Utils.Paging.ClampPage(page);
            pageSize = Utils.Paging.ClampSize(pageSize);
            var offset = (page - 1) * pageSize;
            using var conn = GetConnection();
            conn.Open();

            // 同演员详情页：筛选下沉到 SQL，前端客户端过滤只能作用当前页。
            var where = "WHERE v.seriesid = @seriesid";
            var parameters = new List<SqliteParameter> { new("@seriesid", id) };
            VideoCardQuery.AppendCommonFilters(ref where, parameters, new VideoCardQuery.SourceFilter
            {
                Subtitle = subtitle, Watermark = watermark, Resolution = resolution, HasFile = hasFile
            });

            var countSql = $"SELECT COUNT(*) FROM videos v {VideoCardQuery.FileJoin} {where}";
            using (var countCmd = new SqliteCommand(countSql, conn))
            {
                foreach (var p in parameters) countCmd.Parameters.Add(new SqliteParameter(p.ParameterName, p.Value));
                var total = Convert.ToInt32(countCmd.ExecuteScalar());

                // 系列内顺序（v18 定）：发行时间升序，没填发行时间的排到最后按番号升序。
                // 之前是手工拖出来的 videos.sort_order，撤掉了。日期存的是 YYYY-MM-DD，字典序即时间序。
                var sql = $@"
                    SELECT {VideoCardQuery.Columns}
                    FROM videos v 
                    {VideoCardQuery.FileJoin}
                    {where}
                    ORDER BY CASE WHEN IFNULL(v.release_date, '') = '' THEN 1 ELSE 0 END,
                             v.release_date ASC, v.code ASC, v.id ASC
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
            _logger.LogError(ex, "获取系列影片失败");
            return Ok(new { success = false, message = "获取系列影片失败" });
        }
    }

    /// <summary>
    /// 添加系列
    /// </summary>
    [HttpPost]
    public IActionResult AddSeries([FromBody] VideoSeries series)
    {
        try
        {
            if (string.IsNullOrEmpty(series.Name))
            {
                return Ok(new { success = false, message = "系列名称不能为空" });
            }

            if (string.IsNullOrEmpty(series.Id))
            {
                series.Id = Guid.NewGuid().ToString("N").ToUpper();
            }

            var now = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");
            series.CTime = now;
            series.UTime = now;

            var sql = @"
                INSERT INTO video_series (id, name, alias, link, country, ctime, utime)
                VALUES (@id, @name, @alias, @link, @country, @ctime, @utime)";

            _db.ExecuteNonQuery(sql,
                new SqliteParameter("@id", series.Id),
                new SqliteParameter("@name", series.Name),
                new SqliteParameter("@alias", series.Alias ?? ""),
                new SqliteParameter("@link", series.Link ?? ""),
                new SqliteParameter("@country", series.Country ?? ""),
                new SqliteParameter("@ctime", series.CTime),
                new SqliteParameter("@utime", series.UTime)
            );

            return Ok(new { success = true, data = series });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "添加系列失败");
            return Ok(new { success = false, message = "添加系列失败" });
        }
    }

    /// <summary>
    /// 更新系列
    /// </summary>
    [HttpPut("{id}")]
    public IActionResult UpdateSeries(string id, [FromBody] VideoSeries series)
    {
        try
        {
            var sql = @"
                UPDATE video_series SET 
                    name = @name,
                    alias = @alias,
                    link = @link,
                    country = @country,
                    utime = @utime
                WHERE id = @id";

            var result = _db.ExecuteNonQuery(sql,
                new SqliteParameter("@id", id),
                new SqliteParameter("@name", series.Name ?? ""),
                new SqliteParameter("@alias", series.Alias ?? ""),
                new SqliteParameter("@link", series.Link ?? ""),
                new SqliteParameter("@country", series.Country ?? ""),
                new SqliteParameter("@utime", series.UTime)
            );

            if (result > 0)
                return Ok(new { success = true, message = "更新成功" });
            else
                return Ok(new { success = false, message = "系列不存在" });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "更新系列失败");
            return Ok(new { success = false, message = "更新系列失败" });
        }
    }

    /// <summary>
    /// 删除系列
    /// </summary>
    [Utils.AdminToken]
    [HttpDelete("{id}")]
    public IActionResult DeleteSeries(string id)
    {
        try
        {
            // 将系列下影片的seriesid置为空
            _db.ExecuteNonQuery("UPDATE videos SET seriesid = NULL WHERE seriesid = @seriesid",
                new SqliteParameter("@seriesid", id));

            // 删除系列
            var result = _db.ExecuteNonQuery("DELETE FROM video_series WHERE id = @id",
                new SqliteParameter("@id", id));

            if (result > 0)
                return Ok(new { success = true, message = "删除成功" });
            else
                return Ok(new { success = false, message = "系列不存在" });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "删除系列失败");
            return Ok(new { success = false, message = "删除系列失败" });
        }
    }

    /// <summary>批量改片名的请求体</summary>
    public sealed record RenameTitlesRequest(string? Search, string? Replace);

    /// <summary>
    /// 批量替换本系列下影片名里的某段文字（"第X部"这类统一改法一次换掉）。
    ///
    /// **默认是预览（dryRun=true）**：这一步只读，界面上要先看清"哪几部、改成什么、共几部"，
    /// 点了应用才带 ?dryRun=false 真的写；应用口和管理口令门禁一起挂。
    /// 匹配用 instr() 不用 LIKE：片名里的 % 和 _ 在这就是它自己，不该当通配符。
    /// 替换用 SQLite 的 replace()：大小写敏感，一次换掉同一名里每一处出现——预览与写库同一句，
    /// 所以看到的就是会发生的。
    /// 只动 name：番号（code）、封面与盘上文件都不碰，"文件名跟番号对齐"是校验文件名那件事。
    /// 换完会没名字的（片名正好就是那一段）跳过不写，让它留在预览里被人看见。
    /// </summary>
    [Utils.AdminToken]
    [HttpPost("{id}/rename-titles")]
    public IActionResult RenameTitles(string id, [FromBody] RenameTitlesRequest? req, [FromQuery] bool dryRun = true)
    {
        var from = req?.Search ?? "";
        var to = req?.Replace ?? "";
        if (from.Length == 0) return Ok(new { success = false, message = "要先填「查找」的那段文字" });
        if (from == to) return Ok(new { success = false, message = "查找和替换一模一样，没有要改的" });

        try
        {
            using var conn = GetConnection();
            conn.Open();

            int seriesTotal;
            using (var c = new SqliteCommand("SELECT COUNT(*) FROM videos WHERE seriesid = @id", conn))
            {
                c.Parameters.Add(new SqliteParameter("@id", id));
                seriesTotal = Convert.ToInt32(c.ExecuteScalar());
            }

            const string hit = "seriesid = @id AND instr(IFNULL(name, ''), @from) > 0";
            var rows = new List<object>();
            var blank = 0;
            using (var q = new SqliteCommand(
                       $@"SELECT id, code, name, replace(name, @from, @to) AS new_name,
                                 CASE WHEN TRIM(IFNULL(replace(name, @from, @to), '')) = '' THEN 1 ELSE 0 END AS goes_blank
                            FROM videos WHERE {hit}", conn))
            {
                q.Parameters.Add(new SqliteParameter("@id", id));
                q.Parameters.Add(new SqliteParameter("@from", from));
                q.Parameters.Add(new SqliteParameter("@to", to));
                using var reader = q.ExecuteReader();
                while (reader.Read())
                {
                    if (reader.GetInt32(4) == 1) { blank++; continue; }
                    rows.Add(new
                    {
                        videoId = reader.GetString(0),
                        code = reader.IsDBNull(1) ? "" : reader.GetString(1),
                        before = reader.GetString(2),
                        after = reader.GetString(3)
                    });
                }
            }

            if (dryRun)
                return Ok(new { success = true, data = new { rows, matched = rows.Count, seriesTotal, blankSkipped = blank } });

            int renamed;
            using (var u = new SqliteCommand(
                       $@"UPDATE videos SET name = replace(name, @from, @to)
                           WHERE {hit} AND TRIM(replace(name, @from, @to)) <> ''", conn))
            {
                u.Parameters.Add(new SqliteParameter("@id", id));
                u.Parameters.Add(new SqliteParameter("@from", from));
                u.Parameters.Add(new SqliteParameter("@to", to));
                renamed = u.ExecuteNonQuery();
            }

            _logger.LogInformation("系列 {SeriesId} 批量改片名：「{From}」→「{To}」改了 {N} 部，跳过换完没名字的 {B} 部",
                id, from, to, renamed, blank);

            return Ok(new
            {
                success = true,
                message = $"已改 {renamed} 部" + (blank > 0 ? $"（另有 {blank} 部换完就没名字了，没动）" : ""),
                data = new { renamed, blankSkipped = blank }
            });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "系列批量改片名失败");
            return StatusCode(500, new { success = false, message = Utils.Api.InternalErrorMessage });
        }
    }

    /// <summary>
    /// 地区可选列表（统一取设置里的规范值，与影片/演员一致）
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
}
