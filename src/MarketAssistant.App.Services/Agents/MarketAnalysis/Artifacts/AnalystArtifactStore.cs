namespace MarketAssistant.Services.Agents.MarketAnalysis.Artifacts;

/// <summary>
/// 分析师产物存储（P1-07）：按 Run 隔离保存每位分析师的完整产物，
/// 协调阶段只传摘要，全文通过工具按需读取。
/// </summary>
public interface IAnalystArtifactStore
{
    /// <summary>写入/覆盖指定 Run 下某分析师的产物全文。</summary>
    Task SaveAsync(Guid runId, string analystName, string content, CancellationToken cancellationToken = default);

    /// <summary>读取指定 Run 下某分析师的产物全文；不存在时返回 null。</summary>
    Task<string?> GetAsync(Guid runId, string analystName, CancellationToken cancellationToken = default);
}

/// <summary>
/// 基于文件系统的产物存储实现：%APPDATA%/MarketAssistant/analyst-artifacts/{runId}/{analystName}.md
/// </summary>
public sealed class FileAnalystArtifactStore : IAnalystArtifactStore
{
    /// <summary>产物保留期：超期的 Run 目录整个删除，避免 analyst-artifacts 无界增长。</summary>
    private static readonly TimeSpan RetentionPeriod = TimeSpan.FromDays(30);

    private readonly string _rootDirectory;

    public FileAnalystArtifactStore(string rootDirectory)
    {
        _rootDirectory = rootDirectory;
    }

    /// <summary>
    /// 删除最后写入早于保留期的 Run 目录（随应用启动执行一次），返回删除的 Run 数。
    /// 根目录在首次保存产物前不存在，此时没有可清理的内容。
    /// </summary>
    public int PruneExpired()
    {
        if (!Directory.Exists(_rootDirectory))
            return 0;

        var cutoff = DateTime.UtcNow - RetentionPeriod;
        var expiredRuns = new DirectoryInfo(_rootDirectory)
            .EnumerateDirectories()
            .Where(runDirectory => runDirectory.LastWriteTimeUtc < cutoff)
            .ToList();
        foreach (var runDirectory in expiredRuns)
            runDirectory.Delete(recursive: true);

        return expiredRuns.Count;
    }

    public async Task SaveAsync(Guid runId, string analystName, string content, CancellationToken cancellationToken = default)
    {
        var path = GetPath(runId, analystName);
        // GetPath 恒为 _rootDirectory/<runId>/name.md 结构，目录段必然存在
        Directory.CreateDirectory(Path.GetDirectoryName(path) ?? throw new System.Diagnostics.UnreachableException());
        await File.WriteAllTextAsync(path, content, Encoding.UTF8, cancellationToken);
    }

    public async Task<string?> GetAsync(Guid runId, string analystName, CancellationToken cancellationToken = default)
    {
        var path = GetPath(runId, analystName);
        if (!File.Exists(path))
            return null;

        return await File.ReadAllTextAsync(path, Encoding.UTF8, cancellationToken);
    }

    private string GetPath(Guid runId, string analystName)
    {
        // analystName 为 MAF Agent ASCII Name，仅允许安全字符
        var safeName = string.Concat(analystName.Where(char.IsLetterOrDigit));
        if (string.IsNullOrEmpty(safeName))
            throw new ArgumentException("分析师名称不能为空", nameof(analystName));

        return Path.Combine(_rootDirectory, runId.ToString("N"), $"{safeName}.md");
    }
}