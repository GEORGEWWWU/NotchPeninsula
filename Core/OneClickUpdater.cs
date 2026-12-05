using System.Diagnostics;
using System.IO;
using System.Text;

namespace NotchPeninsula
{
    /// <summary>
    /// 一键更新：宿主立刻退出，把「下载 + 替换 + 重启」全部交给提权 cmd。
    /// cmd 里用 PowerShell 依次尝试镜像，下载完成后杀进程、同名覆盖、启动新版本。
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
                string cmdPath = WriteCmd(target, Mirrors[0] + tail, Mirrors[1] + tail);

                Process.Start(new ProcessStartInfo
                {
                    FileName = "cmd.exe",
                    Arguments = "/c \"" + cmdPath + "\"",
                    UseShellExecute = true,
                    Verb = "runas",
                });

                Logger.Info("[一键更新] 已启动 cmd，宿主退出");
                Environment.Exit(0);
            }
            catch (Exception ex)
            {
                Logger.Error("[一键更新] 启动失败", ex);
            }
        }

        private static string WriteCmd(string target, string url1, string url2)
        {
            string cmdPath = Path.Combine(Path.GetTempPath(), "NPS-update-" + Guid.NewGuid().ToString("N") + ".cmd");
            string ps1Path = Path.ChangeExtension(cmdPath, ".ps1");
            string image = Path.GetFileName(target);
            string temp = Path.Combine(Path.GetTempPath(), "nps-update-" + Guid.NewGuid().ToString("N") + ".exe");

            // 单引号在 PowerShell 单引号字符串里要写成两个；URL 来自远端，不能直接拼。
            static string PsLiteral(string value) => value.Replace("'", "''");

            // 固定优先 edgeone，失败再回退另一个镜像。
            var ps = new StringBuilder();
            ps.AppendLine("$ErrorActionPreference='SilentlyContinue'");
            ps.AppendLine("[Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12");
            ps.AppendLine("try { Invoke-WebRequest -Uri '" + PsLiteral(url1) + "' -OutFile $env:TMPF -UseBasicParsing } catch { try { Invoke-WebRequest -Uri '" + PsLiteral(url2) + "' -OutFile $env:TMPF -UseBasicParsing } catch { } }");
            File.WriteAllText(ps1Path, ps.ToString(), new UTF8Encoding(false));

            var sb = new StringBuilder();
            sb.AppendLine("@echo off");
            sb.AppendLine("title NPS Update");
            sb.AppendLine($"set \"TMPF={temp}\"");
            sb.AppendLine("echo Downloading latest version, please wait...");
            sb.AppendLine($"powershell -NoProfile -ExecutionPolicy Bypass -File \"{ps1Path}\"");
            sb.AppendLine("if not exist \"%TMPF%\" ( echo Download failed. & pause & exit /b 1 )");
            sb.AppendLine("echo Replacing...");
            sb.AppendLine($"taskkill /f /im \"{image}\" >nul 2>&1");
            sb.AppendLine(":retry");
            sb.AppendLine($"move /y \"%TMPF%\" \"{target}\" >nul 2>&1");
            sb.AppendLine("if errorlevel 1 ( timeout /t 1 /nobreak >nul & goto retry )");
            sb.AppendLine($"start \"\" \"{target}\"");
            sb.AppendLine($"del \"{ps1Path}\" >nul 2>&1");
            sb.AppendLine("del \"%~f0\" >nul 2>&1");

            File.WriteAllText(cmdPath, sb.ToString(), new UTF8Encoding(false));
            return cmdPath;
        }
    }
}
