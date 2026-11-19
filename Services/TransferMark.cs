using ckapi.Utils;
using Microsoft.Data.Sqlite;

namespace ckapi.Services;

/// <summary>
/// 「待转移」标识：直接把文件名改成 SDDE-433[待转移].mp4，让任何一台设备浏览共享卷时都看得见，
/// 不用开着库对名字；还原就是把这段标识剥掉。
///
/// 四条口径：
/// · 标识插在扩展名之前，番号仍在最前面。校验文件名（rename-to-code）的判据是"路径里含番号"，
///   后缀形态不会让它把带标识的文件当成名字不对、再给改回去。
/// · 改名与改库必须一起成事：只改盘上的名字，video_files.file_path 就成了死链，
///   播放、封面、每日盘上核对全断。所以改名成功后立刻更新同一行 —— 行还是那一行，
///   字幕/水印两维标记、分辨率、时长、编码都跟着保住，不用重扫。
/// · 加标识前先剥掉已有的，重复点不会攒出 [[待转移][待转移]]；减标识对没带的原样跳过。两边都幂等。
/// · 目标名已被占用一律跳过并说明原因，绝不覆盖。
/// </summary>
public static class TransferMark
{
    public const string Marker = "[待转移]";

    public sealed record Row(string FileId, string VideoCode, string Path, string Target,
        long Size, bool Ok, string? Reason);

    /// <summary>只看文件名部分带没带标识 —— 目录名里万一有这几个字不算</summary>
    public static bool Has(string path)
        => Path.GetFileName(path ?? "").Contains(Marker, StringComparison.Ordinal);

    /// <summary>加标识后的路径（已带则原样返回）</summary>
    public static string Mark(string path) => Has(path) ? path : Insert(Strip(path));

    /// <summary>去掉标识后的路径（没带则原样返回）</summary>
    public static string Unmark(string path) => Strip(path);

    private static string Strip(string path)
    {
        var name = Path.GetFileName(path);
        if (!name.Contains(Marker, StringComparison.Ordinal)) return path;
        return Combine(path, name.Replace(Marker, "", StringComparison.Ordinal));
    }

    private static string Insert(string path)
        => Combine(path, Path.GetFileNameWithoutExtension(path) + Marker + Path.GetExtension(path));

    private static string Combine(string path, string newName)
    {
        var dir = Path.GetDirectoryName(path);
        return string.IsNullOrEmpty(dir) ? newName : Path.Combine(dir, newName);
    }

    /// <summary>
    /// 库里所有文件名带标识的行 —— 还原的清单从这儿来，不依赖界面勾了哪几行。
    /// 用 instr 而不是 LIKE：'[' 在 LIKE 里是字面量没错，但靠方言细节不如靠一个明确的函数。
    /// </summary>
    public static List<Dictionary<string, object?>> Marked(SQLiteHelper db)
    {
        var list = new List<Dictionary<string, object?>>();
        using var conn = db.GetConnection();
        conn.Open();
        using var cmd = new SqliteCommand(@"
            SELECT f.id, IFNULL(f.file_path, ''), IFNULL(f.file_size, 0),
                   IFNULL(v.code, ''), IFNULL(v.name, '')
            FROM video_files f
            JOIN videos v ON v.id = f.video_id
            WHERE instr(f.file_path, @m) > 0
            ORDER BY v.code, f.code", conn);
        cmd.Parameters.Add(new SqliteParameter("@m", Marker));
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            var path = reader.GetString(1);
            list.Add(new Dictionary<string, object?>
            {
                ["fileId"] = reader.GetString(0),
                ["path"] = path,
                ["target"] = Unmark(path),
                ["size"] = reader.GetInt64(2),
                ["videoCode"] = reader.GetString(3),
                ["videoName"] = reader.GetString(4)
            });
        }
        return list;
    }

    /// <summary>
    /// 预检：要动哪几个、动完叫什么、哪几个不能动以及为什么，一次列清。
    /// 只 stat 不写；执行走的是同一份判定，界面上看到的就是会发生的。
    /// </summary>
    public static (List<Row> Rows, List<string> Problems) Plan(
        SQLiteHelper db, IReadOnlyList<string> fileIds, bool remove)
    {
        var rows = new List<Row>();
        var problems = new List<string>();
        if (fileIds.Count == 0)
        {
            problems.Add("没说要动哪些文件");
            return (rows, problems);
        }

        using var conn = db.GetConnection();
        conn.Open();

        var names = fileIds.Select((_, i) => $"@i{i}").ToArray();
        using (var cmd = new SqliteCommand($@"
            SELECT f.id, IFNULL(f.file_path, ''), IFNULL(f.file_size, 0), IFNULL(v.code, '')
            FROM video_files f
            LEFT JOIN videos v ON v.id = f.video_id
            WHERE f.id IN ({string.Join(", ", names)})", conn))
        {
            for (var i = 0; i < fileIds.Count; i++)
                cmd.Parameters.Add(new SqliteParameter(names[i], fileIds[i]));

            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                var (id, path, size, code) = (reader.GetString(0), reader.GetString(1), reader.GetInt64(2), reader.GetString(3));
                rows.Add(Judge(id, path, size, code, remove));
            }
        }

        var missing = fileIds.Count - rows.Count;
        if (missing > 0) problems.Add($"有 {missing} 个 id 在库里找不到对应的版本行");
        return (rows, problems);
    }

    private static Row Judge(string id, string path, long size, string code, bool remove)
    {
        if (string.IsNullOrWhiteSpace(path))
            return new Row(id, code, path, "", size, false, "库里这一行没有文件路径");

        var target = remove ? Unmark(path) : Mark(path);
        if (string.Equals(target, path, StringComparison.Ordinal))
            return new Row(id, code, path, target, size, false,
                remove ? "名字里没有这个标识" : "已经带标识了");
        if (!System.IO.File.Exists(path))
            return new Row(id, code, path, target, size, false, "文件不在盘上");
        if (System.IO.File.Exists(target))
            return new Row(id, code, path, target, size, false, "目标名已被占用");

        return new Row(id, code, path, target, size, true, null);
    }

    /// <summary>
    /// 执行：一个文件一个事务 —— 改名和改库要么一起成，要么一起不算。
    /// 名字改出去了但库没写上的小概率窗口，这里当场把它改回去，不留死链。
    ///
    /// remove=true 时顺带把这一版的扫描结果作废（分辨率/编码/时长/指纹/扫描时间清成未扫，
    /// 并按改名后的文件刷新大小）：还原标识的意思就是"这份文件出去转了一圈回来了"，
    /// 而转出去通常就是重编码，库里留着 H.264 的结论会和实际文件不一致 ——
    /// 清空之后它就重新落进扫描候选，下一轮自己量回来。
    /// 字幕与水印两维是人标的，不在作废范围里：重编码一般不改这两件事，
    /// 要清有「重置」那颗按钮专门干。加标识那一向不动这些，文件内容没变。
    /// </summary>
    public static (int Done, int Failed, long Bytes, List<string> Errors) Apply(
        SQLiteHelper db, IReadOnlyList<Row> rows, bool remove)
    {
        var done = 0;
        var failed = 0;
        long bytes = 0;
        var errors = new List<string>();
        using var conn = db.GetConnection();
        conn.Open();

        foreach (var r in rows.Where(x => x.Ok))
        {
            using var tx = conn.BeginTransaction();
            try
            {
                System.IO.File.Move(r.Path, r.Target, overwrite: false);
                // 大小按改名后的文件现取：还原往往正是"换了一份文件回来"，
                // 留着旧大小会让体积分析按老数字算可省
                var size = new FileInfo(r.Target).Length;
                var sql = remove
                    ? @"UPDATE video_files SET file_path = @p, file_size = @s,
                              res_w = NULL, res_h = NULL, codec = NULL, duration = NULL,
                              fingerprint = NULL, scan_time = NULL
                       WHERE id = @id"
                    : "UPDATE video_files SET file_path = @p, file_size = @s WHERE id = @id";
                using var upd = new SqliteCommand(sql, conn, tx);
                upd.Parameters.Add(new SqliteParameter("@p", r.Target));
                upd.Parameters.Add(new SqliteParameter("@s", size));
                upd.Parameters.Add(new SqliteParameter("@id", r.FileId));
                if (upd.ExecuteNonQuery() == 0) throw new InvalidOperationException("库里没找到这一行");
                tx.Commit();
                done++;
                bytes += size;
            }
            catch (Exception ex)
            {
                tx.Rollback();
                failed++;
                errors.Add($"{Path.GetFileName(r.Path)}：{ex.Message}");
                try
                {
                    if (System.IO.File.Exists(r.Target) && !System.IO.File.Exists(r.Path))
                        System.IO.File.Move(r.Target, r.Path, overwrite: false);
                }
                catch (Exception back)
                {
                    // 回滚没成功才真需要人来看：名字出去了、库还指着原地
                    errors.Add($"回滚失败：{Path.GetFileName(r.Target)} → {Path.GetFileName(r.Path)}：{back.Message}");
                }
            }
        }

        return (done, failed, bytes, errors);
    }
}
