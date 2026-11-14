namespace ckapi.Utils;

/// <summary>
/// 分页参数归一。此前 pageIndex=0 会算出负 OFFSET，pageSize 无上界。
/// </summary>
public static class Paging
{
    /// <summary>单次请求允许的最大条数</summary>
    public const int MaxPageSize = 500;

    public static int ClampSize(int pageSize, int fallback = 20)
    {
        if (pageSize <= 0) return fallback;
        return Math.Min(pageSize, MaxPageSize);
    }

    /// <summary>返回从 1 开始的页码</summary>
    public static int ClampPage(int page) => page < 1 ? 1 : page;

    /// <summary>
    /// 页码入参归一。全站口径是 page（和响应里回显的那个同名），
    /// 但影片/漫画/点赞三个列表早期收的是 pageIndex，外部脚本两种都可能在发，所以两种都认，
    /// 同时给时以 page 为准。以前这三个只认 pageIndex，用 page 调用会被安静地当成第 1 页——
    /// 回显又固定写 "page":1，翻页看起来就像服务端根本不理分页参数。
    /// </summary>
    public static int ResolvePage(int page, int pageIndex) => ClampPage(page > 0 ? page : pageIndex);

    public static int Offset(int page, int pageSize) => (ClampPage(page) - 1) * ClampSize(pageSize);

    /// <summary>返回给前端的 top-N 条数（如今日推荐、相关推荐）</summary>
    public static int ClampCount(int count, int fallback = 12, int max = 100)
    {
        if (count <= 0) return fallback;
        return Math.Min(count, max);
    }
}
