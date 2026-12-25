namespace Lv6.Remark.Tests.Infrastructure;

internal sealed class TemporaryDirectory : IDisposable
{
    public TemporaryDirectory(bool fixedWidthSuffix = false)
    {
        const string prefix = "lv6-remark-test-";
        var directory = Directory.CreateTempSubdirectory(prefix);
        if (fixedWidthSuffix)
        {
            // 浏览窗快照的盘符名包含路径，随机后缀虽在视口外，字宽仍决定水平滚动条的滑块长度。
            // 全角数字保持等宽，移动独占的空目录也不会复用已存在的路径。
            string suffix = System.Security.Cryptography.RandomNumberGenerator.GetString("０１２３４５６７８９", 12);
            directory.MoveTo(Path.Combine(Path.GetTempPath(), prefix + suffix));
        }
        Root = directory.FullName;
    }

    public string Root { get; }
    public string Executable => Path.Combine(Root, "exe");
    public string User => Path.Combine(Root, "user");
    public string PortableSettings => Path.Combine(Executable, "config", "settings.json");
    public string UserSettings => Path.Combine(User, "settings.json");

    public void Dispose() => Directory.Delete(Root, recursive: true);
}
