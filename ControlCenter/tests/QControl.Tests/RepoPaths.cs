namespace QControl.Tests;

/// <summary>
/// 从测试程序集所在目录向上找仓库根（判据：<c>ControlCenter/QControl.slnx</c>）。
/// 只给"要读仓库里某个文件"的用例用 —— 那种用例测的是仓库内容本身，不是程序行为。
/// </summary>
internal static class RepoPaths
{
    public static string Root()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "ControlCenter", "QControl.slnx")))
                return dir.FullName;
            dir = dir.Parent;
        }
        throw new InvalidOperationException(
            "找不到仓库根（ControlCenter/QControl.slnx），起点：" + AppContext.BaseDirectory);
    }

    public static string In(params string[] parts) => Path.Combine([Root(), .. parts]);
}
