namespace ckapi.Utils;

/// <summary>
/// 片源两维的取值口径，前后端各存一份枚举容易漂，后端这边以这里为准：
/// 标记接口按它校验，列表筛选按它校验（不在表里的值一律当"没筛"，不让用户拼进来的字符串进 SQL）。
///
/// 文案与配色在 ckweb/src/scripts/constants.js，两边取值必须一一对应。
/// </summary>
public static class SourceStates
{
    public const string Unknown = "unknown";

    /// <summary>字幕：unknown 未标 · none 发行版本就没字幕 · missing 这片有字幕但这份没带上 · has 有字幕</summary>
    public static readonly string[] Subtitle = { Unknown, "none", "missing", "has" };

    /// <summary>广告水印：unknown 未标 · none 画面干净 · light 角落台标 · heavy 满屏广告</summary>
    public static readonly string[] Watermark = { Unknown, "none", "light", "heavy" };

    public static bool IsSubtitle(string? value) => value is not null && Array.IndexOf(Subtitle, value) >= 0;

    public static bool IsWatermark(string? value) => value is not null && Array.IndexOf(Watermark, value) >= 0;

    /// <summary>
    /// "没看过"的 SQL 口径：**默认版本那一行的两维都没给结论**（都还是 unknown）。
    /// 今日推荐与首页排序用它挑片，不再单开一列存"看过"——
    /// 扫描只写分辨率、不写字幕，所以"有结论"这件事只可能来自人工标记，反推是可靠的。
    /// 反过来也提醒一句：哪天让扫描或别的自动途径去填这两个状态，这个口径就当场失效了
    /// （全站都会变成"有结论"，今日推荐没有片可推）。
    /// 表别名固定为 v（影片）与 df（默认版本行，见 VideoCardQuery.FileJoin，查询必须挂上它）。
    /// IFNULL 是兜底：万一某部片没了默认行，按"没给过结论"算，宁可让它多出现在推荐里，
    /// 也别让一个 NULL 把它从全站榜单上悄悄抹掉。
    /// </summary>
    public const string Unrated =
        "(IFNULL(df.subtitle_state, 'unknown') = 'unknown' AND IFNULL(df.watermark_state, 'unknown') = 'unknown')";

    /// <summary>
    /// 分辨率档位 → SQL 条件。全是写死的常量，没有一处拼用户输入。
    ///
    /// 按**短边**（min(宽,高)）切档，不按高度：横屏的短边就是高度，两种口径对横屏完全等价；
    /// 差别只在竖屏那 188 条——720×1280 按高度会报成"1280p"、1440×2560 更是直接掉进 4K 档，
    /// 而手机视频通行的叫法就是按短边叫 720p / 1440p。
    /// 两个值都在库里存着，详情页原样显示"720×1280"，这里只管归档。
    /// 未扫描的单开一档，好让人看出还有哪些没量过。
    /// 分辨率是每一份文件自己的事（v11 起在 video_files），筛的是默认那一版。
    /// </summary>
    public static readonly IReadOnlyDictionary<string, string> Resolutions =
        new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["unscanned"] = "df.res_h IS NULL",
            ["sd"] = "MIN(df.res_w, df.res_h) < 480",
            ["480"] = "MIN(df.res_w, df.res_h) >= 480 AND MIN(df.res_w, df.res_h) < 720",
            ["720"] = "MIN(df.res_w, df.res_h) >= 720 AND MIN(df.res_w, df.res_h) < 1080",
            ["1080"] = "MIN(df.res_w, df.res_h) >= 1080 AND MIN(df.res_w, df.res_h) < 2048",
            ["2160"] = "MIN(df.res_w, df.res_h) >= 2048"
        };

    /// <summary>
    /// 视频编码四档 → 容器里 sample entry 的 fourcc 集合。库里存的就是扫描读到的原始 fourcc，
    /// 这里只负责"怎么归堆"，不做转写——转写成 H.264 再反查回 avc1 是白白多一层可能出错的映射。
    ///
    /// fourcc 大小写敏感（avc1 与 AVC1 在库里是两个字面量），所以常见变体都列上；
    /// 认不出的那些不当成没筛到，而是落到 other 这一档，界面上叫「其他」——
    /// 宁可让一堆老封装待在"其他"里让人去查，也别静默地把它们筛掉。
    /// 未扫描单开一档，理由与分辨率一样：得让人看出还有哪些文件没量过。
    /// 与分辨率同一口径：筛的是当前作为影片口径的那一版（df 那行），不是任一版本。
    /// </summary>
    private static readonly (string Key, string[] Fourcc)[] CodecGroups =
    {
        ("h264", new[] { "avc1", "avc3", "AiSV", "alic" }),
        ("hevc", new[] { "hev1", "hvc1", "hev2", "hvc2" }),
        ("av1", new[] { "av01" }),
        ("vp9", new[] { "vp09" }),
        ("mpeg4", new[] { "mp4v", "XVID", "xvid", "DX50", "dx50", "DIVX", "divx", "3IV1", "3IV2", "SDP4" }),
    };

    public static readonly IReadOnlyDictionary<string, string> Codecs = BuildCodecs();

    /// <summary>
    /// 某一档对应的 fourcc 集合（"other"/"unscanned" 是反选，没有固定集合）。
    /// 列表筛选之外的场合（比如体积分析接口）要按自己的表别名拼条件时用它，
    /// 别再抄一份四字符清单——两处各写一遍迟早会漂。
    /// </summary>
    public static IReadOnlyList<string>? CodecFourcc(string key)
        => CodecGroups.FirstOrDefault(g => g.Key == key).Fourcc is { Length: > 0 } list ? list : null;

    /// <summary>按调用方给的表别名拼一档编码的 SQL 条件；档位不认识返回 null。</summary>
    public static string? CodecClause(string key, string alias)
    {
        var quoted = (IEnumerable<string> xs) => string.Join(",", xs.Select(x => $"'{x}'"));
        var known = CodecGroups.SelectMany(g => g.Fourcc).ToList();
        return key switch
        {
            "other" => $"IFNULL({alias}.codec, '') <> '' AND {alias}.codec NOT IN ({quoted(known)})",
            "unscanned" => $"IFNULL({alias}.codec, '') = ''",
            _ => CodecFourcc(key) is { } set ? $"{alias}.codec IN ({quoted(set)})" : null
        };
    }

    /// <summary>
    /// 一次 SELECT 把每档编码各数一遍，给列表的「编码」下拉决定哪些档真有货。
    /// 条件仍然从 <see cref="Codecs"/> 那份字典来（这儿不重写四字符清单），
    /// 口径也与筛选一致：数的是影片口径那一版（df 那行），所以"选项存在"和"筛得出结果"是同一件事。
    /// </summary>
    public static string CodecCountSql(string alias = "df") => string.Join(", ",
        Codecs.Keys.Select(k => $"SUM(CASE WHEN {CodecClause(k, alias)} THEN 1 ELSE 0 END) AS \"{k}\""));

    private static Dictionary<string, string> BuildCodecs()
    {
        var known = CodecGroups.SelectMany(g => g.Fourcc).ToList();
        var quoted = string.Join(",", known.Select(f => $"'{f}'"));
        var map = CodecGroups.ToDictionary(
            g => g.Key,
            g => $"df.codec IN ({string.Join(",", g.Fourcc.Select(f => $"'{f}'"))})",
            StringComparer.Ordinal);
        map["other"] = $"IFNULL(df.codec, '') <> '' AND df.codec NOT IN ({quoted})";
        map["unscanned"] = "IFNULL(df.codec, '') = ''";
        return map;
    }
}
