namespace Axinyp.AppFramework.Internal.Plugins;

/// <summary>目录身份与文件归属只用于受信插件的部署检查，不改变插件 ID 的比较规则。</summary>
internal static class PluginPaths
{
    internal enum Verification { Clear, Missing, Link, Unverifiable }

    public static string Normalize(string path) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));

    // 调用方传入规范化的绝对目录。只在大小写不一致时查询父目录的实际条目，
    // 不能把所在操作系统的默认值当成每个目录的大小写规则。
    public static bool SameDirectory(string left, string right)
    {
        if (left == right) return true;
        if (!string.Equals(left, right, StringComparison.OrdinalIgnoreCase)
            || !Directory.Exists(left) || !Directory.Exists(right)) return false;

        try
        {
            while (left != right)
            {
                var parent = Path.GetDirectoryName(left);
                var otherParent = Path.GetDirectoryName(right);
                if (parent is null || otherParent is null)
                    return left.Length == 3 && left[1] == ':'; // 同一盘符的不同大小写。

                var name = Path.GetFileName(left);
                if (name != Path.GetFileName(right))
                {
                    // 两个拼写都能访问且只有一个匹配条目，才视为别名。
                    var matches = Directory.EnumerateDirectories(parent).Where(path =>
                        string.Equals(Path.GetFileName(path), name, StringComparison.OrdinalIgnoreCase));
                    if (matches.Take(2).Count() != 1) return false;
                }
                left = parent;
                right = otherParent;
            }
            return true;
        }
        catch (Exception ex) when (IsAccessFailure(ex)) { return false; }
    }

    public static bool IsPlainDirectory(string path)
    {
        try
        {
            var attributes = File.GetAttributes(path);
            return (attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) == FileAttributes.Directory;
        }
        catch (Exception ex) when (IsAccessFailure(ex)) { return false; }
    }

    public static bool IsPluginDirectory(string directory)
        => Path.GetDirectoryName(directory) is { } root && IsPlainDirectory(root) && IsPlainDirectory(directory);

    // 文件路径由同一个规范化目录拼出，必须保留精确目录前缀和分隔符。
    // 每次访问重新检查根、插件目录和其下每一段，避免沿用发现阶段的旧结论。
    public static Verification VerifyFile(string directory, string path)
    {
        var prefix = directory + Path.DirectorySeparatorChar;
        if (!path.StartsWith(prefix, StringComparison.Ordinal) || !IsPluginDirectory(directory))
            return Verification.Unverifiable;

        var current = directory;
        try
        {
            foreach (var segment in path[prefix.Length..].Split(Path.DirectorySeparatorChar))
            {
                current = Path.Combine(current, segment);
                if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                    return Verification.Link;
            }
            return Verification.Clear;
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return Verification.Missing;
        }
        catch (Exception ex) when (IsAccessFailure(ex)) { return Verification.Unverifiable; }
    }

    private static bool IsAccessFailure(Exception exception)
        => exception is IOException or UnauthorizedAccessException or System.Security.SecurityException;
}
