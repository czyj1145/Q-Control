namespace System.Runtime.CompilerServices
{
    /// <summary>
    /// net48 的 BCL 里没有这个类型，但 C# 9 之后 `init` 访问器 / `record` 要靠它编译
    /// （编译器会往 setter 的 modreq 里写这个名字）。**纯编译期标记**，删了编译不过，
    /// 留着运行时不参与任何逻辑。
    ///
    /// 为什么不去追 .NET Core 的源码把它补全：它本来就没有成员，只有名字有意义。
    /// </summary>
    internal static class IsExternalInit
    {
    }
}

namespace QControl.Setup
{
    using System;
    using System.IO;

    /// <summary>
    /// net48 缺失、但代码里已经用了的小工具。
    ///
    /// 有这些就不必为了"迁回 .NET Framework"把主逻辑改写成另一种风格 ——
    /// 安装器的代码与 net10 时代保持同一份，只是底下多一层垫片。
    /// </summary>
    internal static class Compat
    {
        /// <summary>
        /// 等价于 .NET Core 的 <c>Path.GetRelativePath</c>（net48 没有）。
        ///
        /// <para>
        /// ⚠️ **不能用 Uri 算**（旧实现就是 `MakeRelativeUri`，2026-12-10 审查改掉）：
        /// URI 会做百分号转义、还会把 `#` 之后的内容当 fragment 切掉。目录名里真出现
        /// `%` 或 `#` 时（用户名、`Program Files` 之外的自定义安装路径都可能），算出来的
        /// 相对串和磁盘上的路径不一致 —— 而调用方拿它去比对载荷清单：对不上就判成
        /// 「上一版残留」，**把本版该有的程序文件删掉**。
        /// </para>
        /// <para>
        /// 四个调用点传进来的 <paramref name="path"/> 一律是 <paramref name="relativeTo"/>
        /// 里面的条目（<c>EnumerateFiles</c> / <c>GetFiles</c> 出来的），所以"公共前缀截断"
        /// 就是全部实际需要的语义；真不在其内（跨盘符、UNC 换主机）时回原样绝对路径，
        /// 让调用方自己看得见"这不是我要的那个子路径"，而不是悄悄拿到一个 <c>..\..</c>。
        /// </para>
        /// </summary>
        public static string GetRelativePath(string relativeTo, string path)
        {
            var from = Path.GetFullPath(relativeTo);
            var to = Path.GetFullPath(path);

            if (!from.EndsWith(Path.DirectorySeparatorChar.ToString(), StringComparison.Ordinal)
                && !from.EndsWith(Path.AltDirectorySeparatorChar.ToString(), StringComparison.Ordinal))
                from += Path.DirectorySeparatorChar;

            if (to.StartsWith(from, StringComparison.OrdinalIgnoreCase))
                return to.Substring(from.Length)
                         .TrimStart(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

            return to;
        }

        /// <summary>等价于 .NET Core 的 <c>Path.IsPathFullyQualified</c>（net48 没有）。</summary>
        public static bool IsPathFullyQualified(string path)
        {
            if (string.IsNullOrEmpty(path)) return false;
            if (!Path.IsPathRooted(path)) return false;
            // `\\server\share` 是 UNC，算完整路径；单个 `\foo` 是「当前盘根相对」，不算。
            if (path.StartsWith(@"\\", StringComparison.Ordinal)) return true;
            return !path.StartsWith(@"\", StringComparison.Ordinal);
        }
    }
}
