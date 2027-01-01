using System.Text;

namespace AirToss.Core;

public sealed record AtomicFileHooks(
    Func<string, string, Exception?>? Commit = null,
    Func<string, Exception?>? CleanupTemp = null);

public static class AtomicFile
{
    private static readonly UTF8Encoding Utf8NoBom = new(false);

    public static void WriteAllText(string path, string content, AtomicFileHooks? hooks = null)
    {
        if (string.IsNullOrWhiteSpace(path)) throw new ArgumentException("Path is required.", nameof(path));
        string fullPath = Path.GetFullPath(path);
        Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
        string temp = fullPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            byte[] bytes = Utf8NoBom.GetBytes(content);
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 8192, FileOptions.None))
            {
                stream.Write(bytes, 0, bytes.Length);
                stream.Flush(flushToDisk: true);
            }

            int delayMs = 25;
            int budgetRemainingMs = 500;
            for (int attempt = 0; ; attempt++)
            {
                Exception? failure = null;
                try
                {
                    if (hooks?.Commit is { } commit)
                    {
                        failure = commit(temp, fullPath);
                        if (failure is not null) throw failure;
                    }
                    else
                    {
                        CommitDefault(temp, fullPath);
                    }
                    return;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    failure = ex;
                }

                if (attempt >= 4 || budgetRemainingMs <= 0) throw failure!;
                int sleep = Math.Min(delayMs, budgetRemainingMs);
                delayMs *= 2;
                budgetRemainingMs -= sleep;
                if (hooks?.Commit is null) Thread.Sleep(sleep);
            }
        }
        finally
        {
            try
            {
                if (hooks?.CleanupTemp is { } cleanup)
                {
                    Exception? cleanupError = null;
                    try { cleanupError = cleanup(temp); }
                    catch (Exception hookError) { cleanupError = hookError; }
                    if (cleanupError is not null) TryDeleteDefault(temp);
                }
                else TryDeleteDefault(temp);
            }
            catch
            {
            }
        }
    }

    private static void CommitDefault(string temp, string target)
    {
        if (File.Exists(target))
        {
            try
            {
                File.Replace(temp, target, null);
                return;
            }
            catch (PlatformNotSupportedException)
            {
            }
            catch (IOException) when (!File.Exists(target))
            {
                File.Move(temp, target);
                return;
            }
        }
        File.Move(temp, target, true);
    }

    private static void TryDeleteDefault(string temp)
    {
        try { if (File.Exists(temp)) File.Delete(temp); }
        catch { }
    }
}
