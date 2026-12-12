namespace Mado;

/// <summary>ログ。標準出力に書く。path があればファイルにも書き(サービスの標準出力はどこにも出ないので)、10 MB を超えたら .1 に回す</summary>
internal sealed class FileLog(string? path)
{
    readonly Lock gate = new();

    public void Write(string msg)
    {
        var line = $"{DateTimeOffset.UtcNow:o} {msg}";
        Console.WriteLine(line);
        if (path is null) return;
        lock (gate)
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                if (File.Exists(path) && new FileInfo(path).Length > 10 * 1024 * 1024) File.Move(path, path + ".1", overwrite: true);
                File.AppendAllText(path, line + Environment.NewLine);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }
}
