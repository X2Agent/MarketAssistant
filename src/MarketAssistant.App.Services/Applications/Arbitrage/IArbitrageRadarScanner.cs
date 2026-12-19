namespace MarketAssistant.Applications.Arbitrage;

/// <summary>
/// 套利雷达的一次扫描。独立成接口只为让后台服务的告警边沿逻辑可以用固定快照做测试替身，生产只有一个实现。
/// </summary>
public interface IArbitrageRadarScanner
{
    Task<RadarSnapshot> ScanAsync(ArbitrageRadarSetting settings, CancellationToken cancellationToken = default);
}
