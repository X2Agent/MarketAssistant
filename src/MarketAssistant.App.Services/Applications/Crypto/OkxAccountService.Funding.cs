using System.Globalization;

namespace MarketAssistant.Applications.Crypto;

/// <summary>
/// OKX 资金费流水：来自账单接口（type=8 即 Funding fee），没有专门的资金费历史接口。
/// </summary>
public sealed partial class OkxAccountService
{
    /// <summary>账单接口每页最多 100 条。</summary>
    private const int BillsPageSize = 100;

    /// <summary>
    /// 近 7 天的账单走 <c>bills</c>，更早的（最多 3 个月）走 <c>bills-archive</c>，两个接口参数与返回相同。
    /// 取 6 天为界留 1 天余量：窗口边界上的流水归哪个接口取决于服务端时钟，宁可多走一次归档接口。
    /// </summary>
    private static readonly TimeSpan RecentBillsWindow = TimeSpan.FromDays(6);

    /// <summary>
    /// 某合约自 <paramref name="since"/> 起的资金费账单，按时间升序。账单接口是「最新的在前」翻页，
    /// 取到第一页就推进水位会漏掉更早的流水，所以这里翻到取完为止。账单按合约类型过滤、不按合约名过滤，故在本地再按合约名筛。
    /// </summary>
    public async Task<List<OkxBill>> GetFundingBillsAsync(string symbol, DateTimeOffset since, CancellationToken cancellationToken)
    {
        var instrumentId = ToInstrument(symbol);
        var endpoint = DateTimeOffset.UtcNow - since > RecentBillsWindow ? "bills-archive" : "bills";
        var basePath =
            $"/api/v5/account/{endpoint}?instType=SWAP&type=8&begin={since.ToUnixTimeMilliseconds()}&limit={BillsPageSize}";

        var bills = new List<OkxBill>();
        var path = basePath;
        while (true)
        {
            var response = await SendAsync<OkxBill>(HttpMethod.Get, path, null, cancellationToken);
            EnsureSuccess(response, "查询资金费账单");
            bills.AddRange(response.Data.Where(bill => bill.InstrumentId == instrumentId));

            if (response.Data.Count < BillsPageSize)
                break;

            path = $"{basePath}&after={Uri.EscapeDataString(response.Data[^1].BillId)}";
        }

        return [.. bills.OrderBy(bill => long.Parse(bill.Timestamp, CultureInfo.InvariantCulture))];
    }
}
