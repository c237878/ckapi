namespace ckapi.Utils;

/// <summary>
/// LIKE 的输入处理。`%` 与 `_` 在 LIKE 模式里是通配符，把人打的字直接拼进模式，
/// 搜「50%」会把整个库捞出来、搜「A_1」会误配到「AX1」——这类误配不会报错，只是结果莫名其妙。
///
/// 所以凡是用**用户输入**当关键字的地方都走这里：值用 <see cref="Contains"/> 或 <see cref="Escape"/>
/// 处理过，SQL 那头的每个 LIKE 都必须跟上 <see cref="EscapeClause"/>（SQLite 的 ESCAPE 是按
/// 每个 LIKE 生效的，漏一个那一支就照旧吃通配符）。
/// 代码自己写的模式（<c>'AUTOCODE-%'</c>、<c>'%av-wiki.net%'</c> 这种）不该走这里——
/// 那里的通配符是故意的。
/// </summary>
public static class Like
{
    /// <summary>
    /// 拼在 LIKE 后面的那截。写成常量是因为各处的字符串有 verbatim 与普通之分，
    /// 反斜杠很容易少写一层（<c>@"ESCAPE '\'"</c> 才是对的，普通字符串要写 <c>"ESCAPE '\\'"</c>）。
    /// </summary>
    public const string EscapeClause = @" ESCAPE '\'";

    /// <summary>只转义、不加通配符：给 <c>'%' || @kw || '%'</c> 这种在 SQL 里拼通配符的写法用。</summary>
    public static string Escape(string? value) => (value ?? "")
        .Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_");

    /// <summary>转义完包成"包含"模式，对应原来手写的 <c>$"%{keyword}%"</c>。</summary>
    public static string Contains(string? value) => "%" + Escape(value) + "%";
}
