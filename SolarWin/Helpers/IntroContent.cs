namespace SolarWin.Helpers;

/// <summary>
/// Intro decks shipped with the app: the first-run welcome tour plus one deck per release.
/// Add a new deck here whenever a version ships — <c>IntroContentTests</c> fails when the
/// current release has none.
/// </summary>
public static class IntroContent
{
    public static IntroCatalog Catalog { get; } = new(
    [
        new IntroDeck(
            IntroDeck.WelcomeId,
            "欢迎使用 SolarWin",
            [
                new IntroSlide("Home", "欢迎使用 SolarWin", "首页动态、聊天、帖子、钱包、天气和 AI 都集中在左侧导航，一个窗口里就能切换。"),
                new IntroSlide("Message", "聊天与加密", "私聊和群聊支持 MLS 端到端加密；顶部搜索框可以同时搜用户名和本地聊天记录，引用块可点击跳回原消息。"),
                new IntroSlide("Bullets", "数据中心", "按会话查看消息趋势、活跃热力图和词云，聊天活跃度一目了然。"),
                new IntroSlide("Library", "更多工具", "天气、AI、文件、通知、钱包和点餐都在导航里，需要时再打开。"),
                new IntroSlide("Setting", "随时回看", "在「设置 → 高级与关于」里可以重看这份介绍；应用启动时会自动检查新版本。"),
            ]),
        new IntroDeck(
            IntroDeck.WhatsNewId("2.0.7"),
            "2.0.7 更新了什么",
            [
                new IntroSlide("Refresh", "首页秒开", "首页各分区按账号做了磁盘快照缓存（保留 14 天）：冷启动先显示上次的内容，再由网络结果替换。"),
                new IntroSlide("ViewAll", "首页布局重构", "分区卡片的计数和空状态更稳定，加载中不再闪现「暂无数据」；成长详情面板可以展开和收起。"),
                new IntroSlide("SolidStar", "版本 2.0.7", "本次更新就到这里，之后每次升级都会在这里介绍新功能。"),
            ]),
    ]);
}
