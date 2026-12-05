using System.Diagnostics;
using System.IO;
using System.Text;

namespace NotchPeninsula
{
    /// <summary>
    /// 一键更新：宿主立刻退出，把「下载 + 替换 + 重启」交给提权 PowerShell。
    /// <para>
    /// 这里刻意<b>不</b>落盘任何脚本：逻辑经 <c>-EncodedCommand</c> 随命令行传入。
    /// 早先的写法把 .cmd/.ps1 写进 %TEMP% 再 runas 执行，同用户的低权限进程可以在 UAC 弹出前
    /// 替换脚本内容，等于白送一条提权路径。现在被提权的进程不读取任何用户可写文件。
    /// </para>
    /// <para>
    /// 下载包落在目标 exe 同目录的随机临时名（每次 GUID）：安装目录通常只有管理员可写，落盘期间无法被掉包；
    /// 若目录本身可被普通用户写，攻击者本来就能直接替换 exe，不构成额外提权。
    /// 用随机名而不是 $target 派生名，下载前也就无需删除任何既有文件。
    /// </para>
    /// </summary>
    internal static class OneClickUpdater
    {
        private static readonly string[] Mirrors =
        {
            "https://edgeone.gh-proxy.org/https://github.com",
            "https://gh-proxy.org/https://github.com",
        };

        private const string GitHubPrefix = "https://github.com";

        public static void Start(string version)
        {
            // Win7 没有可用的 PowerShell 5.1/Invoke-WebRequest 行为，直接退回下载站。
            if (Environment.OSVersion.Version.Major < 10)
            {
                try
                {
                    using (Process.Start(new ProcessStartInfo { FileName = UpdateManager.DownloadPageUrl, UseShellExecute = true })) { }
                }
                catch { }
                return;
            }

            try
            {
                string assetUrl = UpdateManager.LatestAssetUrl;
                if (assetUrl.Length == 0 || !assetUrl.StartsWith(GitHubPrefix, StringComparison.OrdinalIgnoreCase))
                {
                    Logger.Error("[一键更新] 没有拿到安装包地址");
                    return;
                }

                string target = Environment.ProcessPath ?? "";
                if (target.Length == 0)
                {
                    Logger.Error("[一键更新] 拿不到当前 exe 路径");
                    return;
                }

                string tail = assetUrl[GitHubPrefix.Length..];
                string script = BuildUpdateScript(target, Mirrors[0] + tail, Mirrors[1] + tail);

                Process.Start(new ProcessStartInfo
                {
                    FileName = "powershell.exe",
                    // -EncodedCommand：脚本以 Base64(UTF-16LE) 随命令行传入，不产生任何临时脚本文件。
                    Arguments = "-NoProfile -ExecutionPolicy Bypass -EncodedCommand "
                                + Convert.ToBase64String(Encoding.Unicode.GetBytes(script)),
                    UseShellExecute = true,
                    Verb = "runas",
                });

                Logger.Info("[一键更新] 已启动提权 PowerShell，宿主退出");
                Environment.Exit(0);
            }
            catch (Exception ex)
            {
                Logger.Error("[一键更新] 启动失败", ex);
            }
        }

        /// <summary>
        /// 生成交给提权 PowerShell 执行的脚本（UTF-16LE 后 Base64，全程不落盘）。
        /// 所有外部字符串一律走 <see cref="PsLiteral"/>，绝不能直接拼进脚本。
        /// </summary>
        private static string BuildUpdateScript(string target, string url1, string url2)
        {
            // PowerShell 单引号字符串里只有 ' 需要写成两个；$、`、% 等其余字符都是字面量。
            static string PsLiteral(string value) => value.Replace("'", "''");

            var ps = new StringBuilder();
            ps.AppendLine("$ErrorActionPreference='SilentlyContinue'");
            ps.AppendLine("[Net.ServicePointManager]::SecurityProtocol=[Net.SecurityProtocolType]::Tls12");
            ps.AppendLine("$target='" + PsLiteral(target) + "'");
            // 随机临时名，且只放在目标同目录 —— 不再用「$target + '.new'」这种可被推导的名字。
            // 提权进程在下载前不会删除任何既有文件，因此不存在「$target 被指向关键文件 → 误删」的路径。
            ps.AppendLine("$dir=[IO.Path]::GetDirectoryName($target)");
            ps.AppendLine("$pending=Join-Path $dir ('.nps-update-' + [guid]::NewGuid().ToString('N') + '.tmp')");
            ps.AppendLine("$image=[IO.Path]::GetFileName($target)");
            ps.AppendLine("Write-Host 'Downloading latest version, please wait...'");
            ps.AppendLine("$ok=$false");
            // 固定优先 edgeone，失败再回退另一个镜像。
            ps.AppendLine("foreach($u in @('" + PsLiteral(url1) + "','" + PsLiteral(url2) + "')){");
            ps.AppendLine("  try{ Invoke-WebRequest -Uri $u -OutFile $pending -UseBasicParsing -TimeoutSec 900");
            ps.AppendLine("       if((Get-Item -LiteralPath $pending).Length -gt 0){ $ok=$true; break } } catch { }");
            ps.AppendLine("  if(Test-Path -LiteralPath $pending){ Remove-Item -LiteralPath $pending -Force }");
            ps.AppendLine("}");
            ps.AppendLine("if(-not $ok){ Write-Host 'Download failed.'; Read-Host 'Press Enter to close' | Out-Null; exit 1 }");
            ps.AppendLine("Write-Host 'Replacing...'");
            // 文件名直接作为参数传给 taskkill，不经过 cmd 解析，& | 等字符不再有特殊含义。
            ps.AppendLine("& taskkill.exe /f /im $image 2>$null | Out-Null");
            ps.AppendLine("for($i=0;$i -lt 60;$i++){ if(-not (Test-Path -LiteralPath $pending)){ break } try{ Move-Item -LiteralPath $pending -Destination $target -Force -ErrorAction Stop }catch{ Start-Sleep -Milliseconds 500 } }");
            ps.AppendLine("if(Test-Path -LiteralPath $pending){ Write-Host 'Replace failed: the file is still in use.'; Read-Host 'Press Enter to close' | Out-Null; exit 1 }");
            ps.AppendLine("Start-Process -FilePath $target -WorkingDirectory ([IO.Path]::GetDirectoryName($target))");
            return ps.ToString();
        }
    }
}
