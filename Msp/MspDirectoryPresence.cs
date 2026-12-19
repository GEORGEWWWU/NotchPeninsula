using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Msp.Discovery;

namespace NotchPeninsula;

/// <summary>
/// MSP 共享目录的在线宣告（替代 SDK 自带 Msp.Presence.DirectoryWrite）。
///
/// <para>为什么不用 SDK 的：ModelSensingProtocol 0.1.0-alpha.1 的 DirectoryWrite.StartRenewal
/// 用一条 fire-and-forget Task 每 10s 重写一次 notchpeninsula.json；而 SDK 自己的 DirectoryScan
/// 随时可能正在用 File.ReadAllText（FileShare.Read）读这个文件。MoveFile(overwrite) 撞上读取
/// 就会抛 UnauthorizedAccessException —— 异常从续约任务里逸出，进程 finalizer 报
/// 「未观察的 Task 异常」并留下 crash 日志（2026-11-22 10:45:30 那次），而且续约任务从此死掉、
/// 时间戳不再刷新，节点会被对端当成离线。</para>
///
/// <para>这里沿用完全相同的文件格式与 10s 周期，但写入失败会短暂退避重试、整个循环兜住所有异常：
/// 偶尔被别的进程占用只会晚几十毫秒写成功，永远不会把任务抛崩。</para>
/// </summary>
internal sealed class MspDirectoryPresence
{
    private static readonly TimeSpan RenewInterval = TimeSpan.FromSeconds(10);
    private static readonly JsonSerializerOptions WriteOptions = new() { WriteIndented = true };

    private readonly string _nodeId;
    private readonly string _path;
    private readonly string _tmpPath;
    private readonly object _gate = new();
    private CancellationTokenSource? _cts;

    public MspDirectoryPresence(string nodeId, string nodesDir)
    {
        _nodeId = nodeId;
        string dir = ExpandUser(nodesDir);
        Directory.CreateDirectory(dir);
        _path = Path.Combine(dir, nodeId + ".json");
        _tmpPath = Path.Combine(dir, nodeId + ".json.tmp");
    }

    public void Start(Endpoint endpoint)
    {
        lock (_gate)
        {
            if (_cts != null) return;
            var cts = new CancellationTokenSource();
            _cts = cts;
            CancellationToken ct = cts.Token;

            // 与 SDK 一样，Start 返回前先同步落盘一次（发现方立刻能看见我们）。
            WriteWithRetry(endpoint);

            Task.Run(async () =>
            {
                try
                {
                    using var timer = new PeriodicTimer(RenewInterval);
                    while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
                        WriteWithRetry(endpoint);
                }
                catch (OperationCanceledException) { }
                catch (Exception ex) { Logger.Warn($"[MSP] 目录宣告续约循环退出: {ex.Message}"); }
            }, CancellationToken.None);
        }
    }

    public void Stop()
    {
        CancellationTokenSource? cts;
        lock (_gate) { cts = _cts; _cts = null; }
        try { cts?.Cancel(); } catch { }
        cts?.Dispose();

        // 与 SDK 的 Withdraw 一致：离场删掉自己的宣告文件；读方恰好占用时短暂重试。
        for (int attempt = 0; attempt < 3; attempt++)
        {
            try { File.Delete(_path); break; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Thread.Sleep(20); }
            catch { break; }
        }
    }

    /// <summary>写临时文件再原子替换；被读者挡住时退避重试，绝不向外抛（除取消失败等真正的编程错误）。</summary>
    private void WriteWithRetry(Endpoint endpoint)
    {
        for (int attempt = 0; attempt < 6; attempt++)
        {
            try
            {
                var decl = new JsonObject
                {
                    ["node_id"] = _nodeId,
                    ["endpoint"] = new JsonObject
                    {
                        ["transport_type"] = endpoint.TransportType,
                        ["address"] = JsonNode.Parse(endpoint.Address.GetRawText())
                    },
                    ["timestamp"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0
                };
                File.WriteAllText(_tmpPath, decl.ToJsonString(WriteOptions), new UTF8Encoding(false));
                File.Move(_tmpPath, _path, overwrite: true);
                return;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // 另一个进程（或 SDK 自己的 DirectoryScan）正在读 → 等一下它读完再换名。
                Thread.Sleep(12 * (attempt + 1));
            }
            catch (Exception ex)
            {
                Logger.Warn($"[MSP] 目录宣告写入失败: {ex.Message}");
                return;
            }
        }
        Logger.Warn("[MSP] 目录宣告写入连续重试失败（文件被别的程序占用），下个周期再试");
    }

    /// <summary>与 SDK 的 Paths.ExpandUser 同一口径：'~' 展开到用户目录。</summary>
    private static string ExpandUser(string path)
    {
        if (string.IsNullOrEmpty(path) || path[0] != '~') return path;
        string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return path.Length == 1 ? home : Path.Combine(home, path[1..].TrimStart('/', '\\'));
    }
}
