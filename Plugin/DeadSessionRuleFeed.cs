namespace NotchPeninsula.Plugins;

/// <summary>
/// 把宿主在线拉取的死会话规则以只读方式暴露给插件。
/// 插件（如 B站）需要按同一份规则决定自己的上报/判定时，读这里即可，
/// 不用再各自维护一份配置。
/// </summary>
public static class DeadSessionRuleFeed
{
    /// <summary>当前生效的规则原文；还没拉到 / 用内置兜底时也有值。</summary>
    public static string RulesJson => DeadSessionRules.CurrentJson;

    /// <summary>当前规则版本，例如 2026.12.05.2。</summary>
    public static string Version => DeadSessionRules.Status.Version;

    /// <summary>规则来源：embedded / cache / network。</summary>
    public static string Origin => DeadSessionRules.Status.Origin.ToString().ToLowerInvariant();
}
