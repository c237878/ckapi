using ckapi.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.Sqlite;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.Formats.Jpeg;
using SixLabors.ImageSharp.Processing;

namespace ckapi.Controllers;

/// <summary>
/// 高能时刻：一部影片的多张经典画面截图，每张带它在片中的时间点。
///
/// 图是浏览器把 video 元素的当前帧画到 canvas 得到的（和详情页「截图」按钮同一份原语），
/// 这边负责存盘、记时间点、出清单。
///
/// 图片目录在设置里（system_settings.snapshotDir）：**没配或者那个目录不在，截图功能就是不可用**，
/// 当场说清楚去哪儿配，而不是悄悄写到别处去。库里只存**文件名**，理由与演员相册一样：
/// 换盘、挪目录时改一条设置就够，不用动几千行数据。
///
/// 为什么每张都存 position：没有它就只是另一池艳图。时间点让它能回指到"哪一秒"，
/// 这也是它和点赞时间点共用一条轴的前提。file_id 同理——"第 1200 秒"只对某一份文件成立
/// （解说版常常只有原版一半长），与 video_likes 同一口径。
/// </summary>
[ApiController]
[Route("api/[controller]")]
public class SnapshotController : ControllerBase
{
    /// <summary>前端画布吐出来的 JPEG 不会大，这条只是挡住直接拿接口POST大文件</summary>
    private const long MaxInboundBytes = 12L * 1024 * 1024;

    /// <summary>原图统一收进这个尺寸：长边 1280 够详情页与灯箱看，也不会把盘撑开</summary>
    private const int MaxLongSide = 1280;

    private const int JpegQuality = 85;

    private readonly IConfiguration _config;
    private readonly ILogger<SnapshotController> _logger;
    private readonly Utils.SQLiteHelper _db;

    public SnapshotController(IConfiguration config, ILogger<SnapshotController> logger, Utils.SQLiteHelper db)
    {
        _config = config;
        _logger = logger;
        _db = db;
    }

    private SqliteConnection GetConnection() => new(_config.GetConnectionString("DefaultConnection"));

    /// <summary>截图目录（设置里的 snapshotDir）。没填返回空串，填了但目录不存在由调用方判。</summary>
    private static string DirOf(SqliteConnection conn)
    {
        using var cmd = new SqliteCommand("SELECT content FROM system_settings WHERE name = 'snapshotDir'", conn);
        return (cmd.ExecuteScalar() as string)?.Trim() ?? "";
    }

    /// <summary>目录状态记录。Exists=false 时 Reason 必须能告诉人下一步做什么。</summary>
    private readonly record struct DirInfo(string Dir, bool Configured, bool Exists, string Reason)
    {
        public static readonly DirInfo Missing = new("", false, false,
            "还没配高能截图目录（设置 → 目录与路径 → 高能截图目录）");
    }

    /// <summary>
    /// 目录状态：界面据此决定按钮是灰的还是能点的，以及灰的时候说什么。
    /// 配了路径但目录还没建 → 顺手建一次（全站写图的口子都是这么办的，
    /// 设置里填一个新目录不该还要另开终端 mkdir）；建不出来才报灰，
    /// 那时原因通常是卷没挂上或没写权限，正是要说清楚的话。
    /// </summary>
    private static DirInfo DirState(string dir)
    {
        if (dir.Length == 0) return DirInfo.Missing;
        if (Directory.Exists(dir)) return new DirInfo(dir, true, true, "");
        try
        {
            Directory.CreateDirectory(dir);
            return new DirInfo(dir, true, true, "");
        }
        catch (Exception ex)
        {
            return new DirInfo(dir, true, false, $"高能截图目录建不出来：{dir}（{ex.Message}）");
        }
    }

    public sealed record SaveRequest(string? FileId, double? Position, string? Image, string? Label);

    /// <summary>
    /// 列表页：按截图时间倒序，能按片名 / 原名 / 番号搜。
    /// 一条 SQL 出图 + 它属于哪部片，界面点卡片时直接拿 videoId 跳详情。
    /// </summary>
    [HttpGet("list")]
    public IActionResult List([FromQuery] int page = 1, [FromQuery] int pageSize = 24, [FromQuery] string? keyword = null)
    {
        page = Utils.Paging.ClampPage(page);
        pageSize = Utils.Paging.ClampSize(pageSize);
        var offset = (page - 1) * pageSize;

        var where = "WHERE 1=1";
        var ps = new List<SqliteParameter>();
        if (!string.IsNullOrWhiteSpace(keyword))
        {
            where += $" AND {VideoCardQuery.KeywordClause("@kw")}";
            ps.Add(new SqliteParameter("@kw", Utils.Like.Contains(keyword)));
        }

        try
        {
            using var conn = GetConnection();
            conn.Open();

            int total;
            using (var c = new SqliteCommand(
                       $@"SELECT COUNT(*) FROM video_snapshots sn JOIN videos v ON v.id = sn.video_id {where}", conn))
            {
                foreach (var p in ps) c.Parameters.Add(p);
                total = Convert.ToInt32(c.ExecuteScalar());
            }

            var list = new List<object>();
            using (var q = new SqliteCommand(
                       $@"SELECT sn.id, sn.video_id, sn.position, sn.file_name, sn.label, sn.ctime,
                                 v.code, v.name
                            FROM video_snapshots sn JOIN videos v ON v.id = sn.video_id
                            {where} ORDER BY sn.ctime DESC LIMIT @limit OFFSET @offset", conn))
            {
                foreach (var p in ps) q.Parameters.Add(p);
                q.Parameters.Add(new SqliteParameter("@limit", pageSize));
                q.Parameters.Add(new SqliteParameter("@offset", offset));
                using var reader = q.ExecuteReader();
                while (reader.Read())
                {
                    var sid = reader.GetString(0);
                    list.Add(new
                    {
                        id = sid,
                        videoId = reader.GetString(1),
                        position = reader.GetDouble(2),
                        label = reader.IsDBNull(4) ? "" : reader.GetString(4),
                        ctime = reader.GetString(5),
                        code = reader.IsDBNull(6) ? "" : reader.GetString(6),
                        name = reader.IsDBNull(7) ? "" : reader.GetString(7),
                        thumbUrl = $"/api/snapshot/{sid}/thumb/m",
                        url = $"/api/snapshot/{sid}/img"
                    });
                }
            }

            return Ok(new { success = true, data = new { list, total } });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "获取高能时刻列表失败");
            return StatusCode(500, new { success = false, message = Utils.Api.InternalErrorMessage });
        }
    }

    /// <summary>某部片的全部截图（详情页时间轴用），顺带把目录状态带回去，省一次请求</summary>
    [HttpGet("video/{id}")]
    public IActionResult ForVideo(string id)
    {
        try
        {
            using var conn = GetConnection();
            conn.Open();
            var dir = DirOf(conn);

            var items = new List<object>();
            using (var q = new SqliteCommand(
                       @"SELECT id, IFNULL(file_id, ''), position, file_name, label, ctime
                         FROM video_snapshots WHERE video_id = @id ORDER BY position", conn))
            {
                q.Parameters.Add(new SqliteParameter("@id", id));
                using var reader = q.ExecuteReader();
                while (reader.Read())
                {
                    var sid = reader.GetString(0);
                    items.Add(new
                    {
                        id = sid,
                        fileId = reader.GetString(1),
                        position = reader.GetDouble(2),
                        label = reader.GetString(4),
                        ctime = reader.GetString(5),
                        thumbUrl = $"/api/snapshot/{sid}/thumb/m",
                        url = $"/api/snapshot/{sid}/img"
                    });
                }
            }

            return Ok(new { success = true, data = new { items, dir = DirState(dir) } });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "获取某片的高能截图失败");
            return StatusCode(500, new { success = false, message = Utils.Api.InternalErrorMessage });
        }
    }

    /// <summary>
    /// 存一张截图。请求体里的 image 是 canvas 的 dataURL（data:image/jpeg;base64,…）。
    ///
    /// 落盘前先真解码一次再重编码：这样库里放的一定是一张能显示的图（前端给什么都有可能），
    /// 顺手把长边收到 1280，目录里不会攒出几百兆的原帧。
    /// </summary>
    [HttpPost("video/{id}")]
    public async Task<IActionResult> Save(string id, [FromBody] SaveRequest req)
    {
        try
        {
            using var conn = GetConnection();
            conn.Open();
            var state = DirState(DirOf(conn));
            if (!state.Exists) return Ok(new { success = false, message = state.Reason });
            var dir = state.Dir;

            string? code;
            using (var c = new SqliteCommand("SELECT code FROM videos WHERE id = @id", conn))
            {
                c.Parameters.Add(new SqliteParameter("@id", id));
                code = c.ExecuteScalar() as string;
            }
            if (code is null) return Ok(new { success = false, message = "这部影片不存在" });

            // 位置只作校验与原样存：没起播时前端传 0，那也是一张"片头那一下"的合法截图
            var position = req?.Position is double p && double.IsFinite(p) && p >= 0 ? Math.Round(p, 1) : 0;

            var bytes = FromDataUrl(req?.Image);
            if (bytes is null or { Length: 0 })
                return Ok(new { success = false, message = "没收到图片数据：先让画面播起来再截" });
            if (bytes.Length > MaxInboundBytes)
                return Ok(new { success = false, message = $"图片太大（{bytes.Length / 1024 / 1024} MB，上限 {MaxInboundBytes / 1024 / 1024} MB）" });

            var id2 = Guid.NewGuid().ToString("N").ToUpper();
            var fileName = $"{id2}.jpg";
            var target = Path.Combine(dir, id, fileName);

            // 先在内存里解好码再落盘：解码失败就不该在目录里留下一个空影片子目录或半张图
            byte[] jpeg;
            try
            {
                using var img = Image.Load(bytes);
                var longSide = Math.Max(img.Width, img.Height);
                if (longSide > MaxLongSide)
                {
                    var scale = (double)MaxLongSide / longSide;
                    img.Mutate(x => x.Resize((int)Math.Round(img.Width * scale), (int)Math.Round(img.Height * scale)));
                }
                using var ms = new MemoryStream();
                await img.SaveAsJpegAsync(ms, new JpegEncoder { Quality = JpegQuality });
                jpeg = ms.ToArray();
            }
            catch (Exception ex) when (ex is UnknownImageFormatException or InvalidImageContentException)
            {
                _logger.LogWarning("高能截图解码失败（影片 {VideoId}）：{Msg}", id, ex.Message);
                return Ok(new { success = false, message = "传回来的不是能解析的图片" });
            }
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            await System.IO.File.WriteAllBytesAsync(target, jpeg);

            // file_id 传了就必须是这部片自己的版本行，不然时间轴会把位置对到错的时长上
            var fileId = OwnedFileId(conn, id, req?.FileId);
            using (var ins = new SqliteCommand(
                       @"INSERT INTO video_snapshots (id, video_id, file_id, position, file_name, label, ctime)
                         VALUES (@id, @vid, @fid, @pos, @fn, @label, @ctime)", conn))
            {
                ins.Parameters.Add(new SqliteParameter("@id", id2));
                ins.Parameters.Add(new SqliteParameter("@vid", id));
                ins.Parameters.Add(new SqliteParameter("@fid", (object?)fileId ?? DBNull.Value));
                ins.Parameters.Add(new SqliteParameter("@pos", position));
                ins.Parameters.Add(new SqliteParameter("@fn", fileName));
                ins.Parameters.Add(new SqliteParameter("@label", (req?.Label ?? "").Trim()));
                ins.Parameters.Add(new SqliteParameter("@ctime", DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss")));
                ins.ExecuteNonQuery();
            }

            return Ok(new
            {
                success = true,
                message = position > 0 ? $"已存入高能时刻（{FormatPos(position)}）" : "已存入高能时刻",
                data = new { id = id2, videoId = id, fileId = fileId, position, thumbUrl = $"/api/snapshot/{id2}/thumb/m", url = $"/api/snapshot/{id2}/img" }
            });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "保存高能截图失败");
            return StatusCode(500, new { success = false, message = Utils.Api.InternalErrorMessage });
        }
    }

    /// <summary>删一条截图，连盘上那个文件一起（和演员相册同一口径）</summary>
    [Utils.AdminToken]
    [HttpDelete("{id}")]
    public IActionResult Delete(string id)
    {
        try
        {
            using var conn = GetConnection();
            conn.Open();
            var dir = DirOf(conn);

            string? videoId = null, fileName = null;
            using (var q = new SqliteCommand("SELECT video_id, file_name FROM video_snapshots WHERE id = @id", conn))
            {
                q.Parameters.Add(new SqliteParameter("@id", id));
                using var reader = q.ExecuteReader();
                if (!reader.Read()) return Ok(new { success = false, message = "这条截图不存在" });
                videoId = reader.GetString(0);
                fileName = Utils.SafePath.AsFileName(reader.GetString(1));
            }

            using (var del = new SqliteCommand("DELETE FROM video_snapshots WHERE id = @id", conn))
            {
                del.Parameters.Add(new SqliteParameter("@id", id));
                del.ExecuteNonQuery();
            }

            var removed = false;
            if (dir.Length > 0 && fileName is not null)
            {
                var path = Path.Combine(dir, videoId!, fileName);
                if (System.IO.File.Exists(path))
                {
                    System.IO.File.Delete(path);
                    removed = true;
                }
            }
            _logger.LogInformation("删掉高能时刻 {Id}（影片 {VideoId}，{File}）", id, videoId, removed ? "含图片文件" : "图片文件本来不在");

            return Ok(new { success = true, message = removed ? "已删除，图片文件一并删掉" : "已删除记录（盘上本来没有那个文件）" });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "删除高能截图失败");
            return StatusCode(500, new { success = false, message = Utils.Api.InternalErrorMessage });
        }
    }

    /// <summary>原图（列表页点开看的那张）。表里没有的行不给读，路径也就不由外部拼。</summary>
    [HttpGet("{id}/img")]
    public IActionResult Original(string id)
    {
        var found = Locate(id, out var path, out var dir);
        if (found is null) return NotFound();
        if (path is null || !System.IO.File.Exists(path)) return NotFound();
        Response.Headers.CacheControl = "public, max-age=31536000, immutable";
        return PhysicalFile(path, "image/jpeg");
    }

    /// <summary>缩略图（网格与时间轴悬停预览）。走全站共用那一套档位与缓存目录。</summary>
    [HttpGet("{id}/thumb/{size}")]
    public IActionResult Thumb(string id, string size)
    {
        var width = Utils.Thumbs.WidthOf(size);
        if (width == 0) return NotFound();
        var found = Locate(id, out var path, out var dir);
        if (found is null || path is null || !System.IO.File.Exists(path)) return NotFound();

        var cacheRoot = Utils.Thumbs.CacheRoot(_config, _db.GetDbPath());
        var thumb = Utils.Thumbs.Ensure(path, cacheRoot, found, Path.GetFileNameWithoutExtension(path), width, out _, out _);
        if (thumb is null) return NotFound();

        Response.Headers.CacheControl = "public, max-age=31536000, immutable";
        return PhysicalFile(thumb.Value.Path, "image/webp");
    }

    /// <summary>
    /// 按 id 找到盘上那个文件。返回表里给的 video_id（当缩略图缓存的子目录键），
    /// 找不到行或目录没配则返回 null。文件名取自表，绝不拼用户传进来的路径。
    /// </summary>
    private string? Locate(string id, out string? path, out string? dir)
    {
        path = dir = null;
        using var conn = GetConnection();
        conn.Open();
        using var q = new SqliteCommand("SELECT video_id, file_name FROM video_snapshots WHERE id = @id", conn);
        q.Parameters.Add(new SqliteParameter("@id", id));
        using var reader = q.ExecuteReader();
        if (!reader.Read()) return null;

        var videoId = reader.GetString(0);
        var fileName = Utils.SafePath.AsFileName(reader.GetString(1));
        if (fileName is null) return null;

        var d = DirOf(conn);
        if (d.Length == 0) return null;
        dir = d;
        path = Path.Combine(d, videoId, fileName);
        return videoId;
    }

    /// <summary>dataURL → 字节。前缀不是 image/* 或 base64 的一律当没收到。</summary>
    private static byte[]? FromDataUrl(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var comma = raw.IndexOf(',');
        var head = comma > 0 ? raw[..comma] : "";
        if (comma > 0 && (!head.StartsWith("data:image/", StringComparison.OrdinalIgnoreCase) || !head.Contains("base64"))) return null;
        var body = comma > 0 ? raw[(comma + 1)..] : raw;
        try
        {
            return Convert.FromBase64String(body);
        }
        catch (FormatException)
        {
            return null;
        }
    }

    /// <summary>
    /// 时间点必须挂到一个版本行上（"第 1200 秒"只对某一份文件成立）。
    /// 界面总是带当前那一版；直接调接口的人可能不带，那就退到影片口径那一版——
    /// 留空会在详情页时间轴上凭空多出一条没有标尺的"原版"轴，比挂错版更难解释。
    /// </summary>
    private static string? OwnedFileId(SqliteConnection conn, string videoId, string? fileId)
    {
        if (!string.IsNullOrWhiteSpace(fileId))
        {
            using (var q = new SqliteCommand("SELECT COUNT(*) FROM video_files WHERE id = @f AND video_id = @v", conn))
            {
                q.Parameters.Add(new SqliteParameter("@f", fileId));
                q.Parameters.Add(new SqliteParameter("@v", videoId));
                if (Convert.ToInt32(q.ExecuteScalar()) > 0) return fileId;
            }
        }
        using (var q = new SqliteCommand(
                   "SELECT id FROM video_files WHERE video_id = @v ORDER BY is_default DESC LIMIT 1", conn))
        {
            q.Parameters.Add(new SqliteParameter("@v", videoId));
            return q.ExecuteScalar() as string;
        }
    }

    private static string FormatPos(double sec)
    {
        var s = (int)Math.Round(sec);
        var h = s / 3600;
        return h > 0 ? $"{h}:{s % 3600 / 60:00}:{s % 60:00}" : $"{s / 60}:{s % 60:00}";
    }
}
