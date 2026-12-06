// 岛仔 SDK v1 示例：每次调用从头运行，只靠 input.storage 记住上一次的结果。
function refresh(input) {
  const settings = input.settings || {};
  const title = settings.title || "发薪倒计时";
  const target = Date.parse(settings.target || "2026-12-15");
  const today = Date.parse(input.today);
  const days = Math.max(0, Math.round((target - today) / 86400000));

  const runs = (input.storage && input.storage.runs ? input.storage.runs : 0) + 1;
  const points = (input.storage && input.storage.points ? input.storage.points : []).concat([days]).slice(-12);

  return {
    card: title + " · " + days + " 天",
    pinned: { text: title, value: days + " 天", icon: "clock" },
    status: {
      state: days <= 3 ? "warn" : "normal",
      label: title,
      summary: "距离 " + (settings.target || "2026-12-15") + " 还有 " + days + " 天，已刷新 " + runs + " 次。",
      progress_pct: Math.max(0, Math.min(100, 100 - days)),
      metrics: [
        { label: "剩余天数", value: String(days) },
        { label: "已运行", value: runs + " 次" }
      ],
      items: [
        { text: "数据来源", value: "本机脚本" },
        { text: "刷新间隔", value: "30 秒" },
        { text: "存储", value: input.storage ? "已持久化" : "首次运行" }
      ],
      series: points,
      tags: ["demo", "jscompat"],
      note: "由 NPS 的岛仔兼容层执行（Jint）"
    },
    storage: { runs: runs, points: points }
  };
}
